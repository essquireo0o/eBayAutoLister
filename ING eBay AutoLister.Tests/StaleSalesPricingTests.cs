using ING_eBay_AutoLister.Models;
using ING_eBay_AutoLister.Services;

namespace ING_eBay_AutoLister.Tests;

// Owner, 2027-01-01: a used Antminer KS5 was appraised at $1,225 when they sell for $200 to $400.
// The sales below are the real ones behind that answer.
public class StaleSalesPricingTests
{
    private static MarketplaceComparableResult Sale(decimal price, int daysAgo, int score = 50) => new()
    {
        ItemId = Guid.NewGuid().ToString("N"), Title = "Bitmain Antminer KS5 20TH", SoldPrice = price,
        TotalPrice = price, Quantity = 1, MatchScore = score, SoldDate = DateTime.UtcNow.AddDays(-daysAgo),
    };

    private static readonly List<MarketplaceComparableResult> Ks5 =
    [
        Sale(389.55m, 14), Sale(200m, 113), Sale(568.68m, 227), Sale(750m, 225), Sale(350m, 241),
        Sale(500m, 323), Sale(520m, 356), Sale(950m, 501), Sale(1200m, 526), Sale(1200m, 577),
        Sale(1799m, 633), Sale(2000m, 550), Sale(2000m, 806), Sale(2899m, 798), Sale(2900m, 785),
    ];

    [Fact]
    public void Too_few_recent_sales_widens_a_step_at_a_time_not_to_all_history()
    {
        var three = MarketPriceEstimator.NearestSales(Enumerable.Range(0, 8).Select(i => Sale(300, 100 + i)).Concat([Sale(2000, 700)]).ToList(), DateTime.UtcNow, out var days);
        Assert.Equal(180, days);
        Assert.DoesNotContain(three, s => s.SoldPrice == 2000m);
    }

    [Fact]
    public async Task A_miner_is_priced_from_this_years_sales_not_the_boom()
    {
        var root = Path.Combine(Path.GetTempPath(), "stale-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        var log = new ActionLog();
        var market = new TerapeakMarketService(
            new TerapeakService(Path.Combine(root, "no-session.json"), Path.Combine(root, "profile"), log),
            new TerapeakPriceCache(new ListingDatabase(new StubWebHostEnvironment { ContentRootPath = root })), log);
        var target = new ProductNormalizer(new ProductIdentityExtractor()).Normalize("Bitmain Antminer KS5");

        var priced = await new MarketPriceEstimator(market).EstimateAsync(target, Ks5, "Bitmain Antminer KS5", "FIXED_PRICE", false);

        Assert.InRange(priced.ExpectedSalePrice!.Value, 200m, 520m);
        Assert.InRange(priced.MedianPrice!.Value, 200m, 520m);
    }

    [Theory]
    [InlineData("Bitmain Antminer KS5 Pro 21th IN USA w/15ft L6-30P")]
    [InlineData("Bitmain Antminer KS5 Pro 21Th/s")]
    [InlineData("Bitmain Antminer KS5 Pro 21 TH/s")]
    public void A_hashrate_is_read_in_either_case(string listing) =>
        Assert.Null(MinerIdentity.Parse("Bitmain Antminer KS5 Pro 21TH")!.ExclusionFor(listing));
}
