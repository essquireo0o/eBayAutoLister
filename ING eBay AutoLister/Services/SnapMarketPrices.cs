using ING_eBay_AutoLister.Models;

namespace ING_eBay_AutoLister.Services;

public sealed record SnapPriceSource(
    string Source, string Status, int Count, decimal? Low, decimal? Median, decimal? High, string? Url);

public static class SnapMarketPrices
{
    public static Task<SnapPriceSource[]> LookupAsync(string query, string? condition,
        EbayService ebay, IMarketplaceRepository marketplace, ProductNormalizer normalizer,
        ComparableMatcher matcher, AmazonPriceService amazon, CancellationToken ct)
    {
        var target = normalizer.Normalize(query);
        var encoded = Uri.EscapeDataString(query);
        var conditionGroup = condition?.Trim().ToUpperInvariant() switch
        {
            "NEW" or "NEW_OTHER" => "NEW",
            string value when value.StartsWith("USED") => "USED",
            string value when value.Contains("REFURBISHED") => "REFURBISHED",
            "FOR_PARTS" or "FOR_PARTS_OR_NOT_WORKING" => "FOR_PARTS",
            _ => null,
        };
        return Task.WhenAll(
            ReadAsync("sold_database", null, async token =>
            {
                if (!await marketplace.IsAvailableAsync(token))
                    throw new InvalidOperationException("Sold-history database is unavailable.");
                var rows = await marketplace.SearchByKeywordAsync(query,
                    filters: conditionGroup is null ? null : new MarketplaceSearchFilters { Condition = conditionGroup },
                    limit: 24, ct: token);
                return MarketplacePricingCalculator.RemovePriceOutliers(rows)
                    .Where(row => row.SoldPrice > 0 && Matches(row)).Select(row => row.SoldPrice);
            }, ct),
            ReadAsync("ebay_active", $"https://www.ebay.com/sch/i.html?_nkw={encoded}&LH_BIN=1", async token =>
            {
                var rows = await ebay.SearchEndingSoonAsync(query, limit: 30, condition: conditionGroup, minPrice: 0.01m, listingType: "FIXED_PRICE", sortOverride: EbayScanFilters.BestMatch)
                    .WaitAsync(token);
                return rows.Where(row => row.Price > 0 && Matches(new() { Title = row.Title, Condition = row.Condition }))
                    .GroupBy(row => string.IsNullOrEmpty(row.ItemId) ? row.Url : row.ItemId)
                    .Select(group => group.First().Price);
            }, ct),
            AmazonAsync());

        // Amazon's current asking prices for the same product (new unless the item is second-hand). "unconfigured"
        // is its own answer, not a failure: the app then shows the plain search link, exactly as before.
        async Task<SnapPriceSource> AmazonAsync()
        {
            var url = $"https://www.amazon.com/s?k={encoded}";
            if (!amazon.Ready) return new("amazon", "unconfigured", 0, null, null, null, url);
            var used = conditionGroup is "USED" or "REFURBISHED" or "FOR_PARTS";
            return await ReadAsync("amazon", url, async token =>
            {
                var answer = await amazon.LookupAsync(query, used, title => Matches(new() { Title = title }), token);
                if (answer.Status == AmazonPriceStatus.Unavailable) throw new InvalidOperationException(answer.Detail);
                return answer.Prices;
            }, ct);
        }

        bool Matches(MarketplaceComparableResult row)
        {
            var match = matcher.Match(target, row);
            return !match.Excluded && match.Tier >= MatchTier.TitleSimilarity && match.Comparable.Quantity == target.Quantity;
        }
    }

    private static async Task<SnapPriceSource> ReadAsync(string source, string? url,
        Func<CancellationToken, Task<IEnumerable<decimal>>> lookup, CancellationToken ct)
    {
        try
        {
            using var budget = CancellationTokenSource.CreateLinkedTokenSource(ct);
            budget.CancelAfter(TimeSpan.FromSeconds(6));
            var prices = (await lookup(budget.Token).WaitAsync(budget.Token))
                .Where(price => price > 0).Order().ToList();
            return prices.Count == 0 ? Empty("no_matches") :
                new(source, "ok", prices.Count, prices[0], Math.Round(MarketplacePricingCalculator.Median(prices), 2), prices[^1], url);
        }
        catch (Exception) when (!ct.IsCancellationRequested)
        {
            return Empty("unavailable");
        }

        SnapPriceSource Empty(string status) => new(source, status, 0, null, null, null, url);
    }
}
