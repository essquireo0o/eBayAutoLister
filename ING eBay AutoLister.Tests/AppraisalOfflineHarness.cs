using System.Text;
using ING_eBay_AutoLister.Models;
using ING_eBay_AutoLister.Services;

namespace ING_eBay_AutoLister.Tests;

// Opt-in harness, not a test of anything: it runs the REAL sold-comps repository, matcher and price
// estimator - wired the way /api/snap wires them through AnalyzeProductAsync - against a real comps
// database opened read-only, for a list of typed titles, and writes the comps chosen and the price.
//
//   ING_APPRAISAL_DB      path to a Marketplace.db (opened read-only; nothing is ever written to it)
//   ING_APPRAISAL_TITLES  text file, one "title" or "title|reference price" per line
//   ING_APPRAISAL_OUT     where to write the report
//
// With none of those set it does nothing, so the ordinary test run never touches a real database.
[Collection(PooledSqliteTests.Name)]
public class AppraisalOfflineHarness
{
    [Fact]
    public async Task Run()
    {
        var dbPath = Environment.GetEnvironmentVariable("ING_APPRAISAL_DB");
        var titlesPath = Environment.GetEnvironmentVariable("ING_APPRAISAL_TITLES");
        var outPath = Environment.GetEnvironmentVariable("ING_APPRAISAL_OUT");
        if (string.IsNullOrEmpty(dbPath) || string.IsNullOrEmpty(titlesPath) || string.IsNullOrEmpty(outPath)) return;

        var root = Path.Combine(Path.GetTempPath(), "ing-appraisal-harness-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        var report = new StringBuilder();
        var table = new StringBuilder();
        try
        {
            var log = new ActionLog();
            var normalizer = new ProductNormalizer(new ProductIdentityExtractor());
            var matcher = new ComparableMatcher(normalizer);
            var market = new TerapeakMarketService(
                new TerapeakService(Path.Combine(root, "no-session.json"), Path.Combine(root, "profile"), log),
                new TerapeakPriceCache(new ListingDatabase(new StubWebHostEnvironment { ContentRootPath = root })), log);
            var estimator = new MarketPriceEstimator(market, calibration: null, calibrationEnabled: false, log: log);
            var repo = new MarketplaceRepository(new ExternalMarketplaceDb(dbPath), log, new LiquidityScoringService(), normalizer, matcher);

            foreach (var line in await File.ReadAllLinesAsync(titlesPath))
            {
                if (string.IsNullOrWhiteSpace(line)) continue;
                var parts = line.Split('|');
                var title = parts[0].Trim();
                var reference = parts.Length > 1 ? parts[1].Trim() : "";

                var sw = System.Diagnostics.Stopwatch.StartNew();
                var target = normalizer.Normalize(title);
                var summary = await repo.FindComparablesAsync(new MarketplaceLookupRequest
                {
                    PartNumber = target.PartNumber, Model = target.Model, Brand = target.Brand,
                    Category = target.Category, Keywords = title, Condition = target.Condition, MaxComparables = 20,
                });
                // As AnalyzeProductAsync does: priced from the wide sample when there is one.
                IReadOnlyList<MarketplaceComparableResult> priceComps =
                    summary.PriceSample.Count > summary.ComparableListings.Count ? summary.PriceSample : summary.ComparableListings;
                var est = await estimator.EstimateAsync(target, priceComps, title, "FIXED_PRICE", allowRealTerapeakScrape: false);
                sw.Stop();

                // ...and as /api/snap does next: the category's valuation rule decides whether those
                // comps may price it at all. No ask, because nobody typed one.
                var listing = new LocalSupplyListing { Source = "snap", ItemId = "snap", Title = title, Price = 0m, IsAppraisal = true };
                var category = ResaleCategoryCatalog.Classify(listing);
                var refusal = "";
                if (est.ExpectedSalePrice is > 0m)
                {
                    var valued = ResaleValuationRegistry.Default.Value(category, listing, new ResalePricing
                    {
                        LookupTitle = title, Median = est.MedianPrice, ExpectedSale = est.ExpectedSalePrice,
                        SoldCompCount = summary.ComparableListings.Count, PricedCompCount = est.PricedOnCompCount,
                        IdentityVerified = est.IdentityVerified,
                    });
                    if (valued.Pricing is null) refusal = valued.Valuation.Note;
                }
                var shown = refusal.Length > 0 ? "none" : est.ExpectedSalePrice?.ToString("0.00") ?? "none";
                var span = priceComps.Where(c => c.SoldDate.HasValue).Select(c => c.SoldDate!.Value).ToList();

                report.AppendLine($"=== {title}  (reference {reference})");
                report.AppendLine($"    identity: brand={target.Brand} model={target.Model} part={target.PartNumber} cat={target.Category} cap={target.Capacity} gen={target.Generation} size={target.Size} proc={target.Processor}");
                report.AppendLine($"    expected={est.ExpectedSalePrice} median={est.MedianPrice} p25={est.Percentile25} p75={est.Percentile75} comps={summary.ComparableListings.Count} sample={priceComps.Count} ({(span.Count > 0 ? $"{span.Min():yyyy-MM-dd}..{span.Max():yyyy-MM-dd}" : "undated")}) category={category.Id}{(refusal.Length > 0 ? " REFUSED: " + refusal : "")} pricedOn={est.PricedOnCompCount} identityVerified={est.IdentityVerified} {sw.ElapsedMilliseconds}ms");
                foreach (var c in summary.ComparableListings.OrderBy(c => c.SoldPrice))
                    report.AppendLine($"      {c.SoldPrice,9:0.00}  s{c.MatchScore,3}  {c.SoldDate:yyyy-MM-dd}  {c.Title}");
                table.AppendLine($"{title} | {reference} | {shown} | {est.PricedOnCompCount}");
            }
        }
        finally
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            try { Directory.Delete(root, recursive: true); } catch { }
        }
        await File.WriteAllTextAsync(outPath, "TITLE | REFERENCE | PRICE | PRICED ON\n" + table + "\n\n" + report);
    }
}
