using System.Net;
using System.Text.Json;

namespace ING_eBay_AutoLister.Services;

// ── What an item costs on Amazon right now ───────────────────────────────────────────────────
// Three reads of the Selling Partner API, none of which writes anything:
//
//   1. Catalog Items   /catalog/2022-04-01/items?keywords=…          which products (ASINs) match the words
//   2. Product Pricing /products/pricing/v0/competitivePrice?Asins=… the featured-offer ("Buy Box") price of each
//   3. Product Pricing /products/pricing/v0/items/{asin}/offers      the lowest offers of the best match, in the
//                                                                    condition asked for (this is where USED lives)
//
// These are ASKING prices: what sellers on Amazon want today. They are not sales. For a new, boxed, catalogued
// product that is the retail ceiling a buyer compares against; for anything Amazon does not catalogue (antiques,
// one-offs) the honest answer is "no matches", and that is what comes back.
//
// Nothing is guessed. A catalogue hit is only priced if the caller's matcher accepts its title, so a keyword search
// that returns a phone case for a phone query contributes nothing instead of a confident wrong number.

/// <summary>Why Amazon had no price to give, or that it did.</summary>
public enum AmazonPriceStatus
{
    Ok,
    /// <summary>Amazon answered and nothing it sells matched the item.</summary>
    NoMatches,
    /// <summary>No production Amazon connection on this deployment. The sandbox counts as none: it replays fixed
    /// luggage data whatever is asked, and a real-looking price for the wrong product is worse than no price.</summary>
    Unconfigured,
    /// <summary>Amazon refused or failed (expired grant, missing role, throttled, down).</summary>
    Unavailable,
}

public sealed record AmazonCatalogMatch(string Asin, string Title);

public sealed record AmazonPriceAnswer(AmazonPriceStatus Status, IReadOnlyList<decimal> Prices, IReadOnlyList<AmazonCatalogMatch> Matches, string Detail = "");

/// <summary>Reading Amazon's JSON. Pure, so every shape is testable without Amazon.</summary>
public static class AmazonPriceParser
{
    /// <summary>The catalogue search answer as (ASIN, title) pairs, in Amazon's own relevance order.</summary>
    public static List<AmazonCatalogMatch> CatalogMatches(string json)
    {
        var found = new List<AmazonCatalogMatch>();
        using var doc = JsonDocument.Parse(json);
        if (!doc.RootElement.TryGetProperty("items", out var items) || items.ValueKind != JsonValueKind.Array) return found;
        foreach (var item in items.EnumerateArray())
        {
            var asin = Text(item, "asin");
            if (asin.Length == 0 || !item.TryGetProperty("summaries", out var summaries) || summaries.ValueKind != JsonValueKind.Array) continue;
            var title = summaries.EnumerateArray().Select(s => Text(s, "itemName")).FirstOrDefault(t => t.Length > 0) ?? "";
            if (title.Length > 0) found.Add(new AmazonCatalogMatch(asin, title));
        }
        return found;
    }

    /// <summary>Featured-offer prices from getCompetitivePricing: one per ASIN that has one in the wanted condition.</summary>
    public static List<decimal> CompetitivePrices(string json, bool used, string currency = "USD")
    {
        var prices = new List<decimal>();
        using var doc = JsonDocument.Parse(json);
        if (!doc.RootElement.TryGetProperty("payload", out var payload) || payload.ValueKind != JsonValueKind.Array) return prices;
        foreach (var entry in payload.EnumerateArray())
        {
            if (!entry.TryGetProperty("Product", out var product) || !product.TryGetProperty("CompetitivePricing", out var pricing) ||
                !pricing.TryGetProperty("CompetitivePrices", out var list) || list.ValueKind != JsonValueKind.Array) continue;
            foreach (var row in list.EnumerateArray())
            {
                if (IsUsed(Text(row, "condition")) != used || !row.TryGetProperty("Price", out var price)) continue;
                if (Landed(price, currency) is decimal amount) { prices.Add(amount); break; }
            }
        }
        return prices;
    }

    /// <summary>Lowest and featured prices from getItemOffers for one ASIN, in the wanted condition.</summary>
    public static List<decimal> OfferPrices(string json, bool used, string currency = "USD")
    {
        var prices = new List<decimal>();
        using var doc = JsonDocument.Parse(json);
        if (!doc.RootElement.TryGetProperty("payload", out var payload) || !payload.TryGetProperty("Summary", out var summary)) return prices;
        foreach (var name in new[] { "LowestPrices", "BuyBoxPrices" })
        {
            if (!summary.TryGetProperty(name, out var list) || list.ValueKind != JsonValueKind.Array) continue;
            foreach (var row in list.EnumerateArray())
                if (IsUsed(Text(row, "condition")) == used && Landed(row, currency) is decimal amount) prices.Add(amount);
        }
        return prices.Distinct().ToList();
    }

    // Amazon's conditions are New, Used, Collectible, Refurbished, Club. Everything that is not New is second-hand
    // for the purpose of "what would a used one cost me".
    private static bool IsUsed(string condition) => condition.Length > 0 && !condition.Equals("new", StringComparison.OrdinalIgnoreCase);

    // What the buyer pays: the landed price (item + shipping) when Amazon gives it, else item plus shipping.
    private static decimal? Landed(JsonElement row, string currency)
    {
        if (Money(row, "LandedPrice", currency) is decimal landed && landed > 0) return landed;
        if (Money(row, "ListingPrice", currency) is decimal listing && listing > 0) return listing + (Money(row, "Shipping", currency) ?? 0m);
        return null;
    }

    private static decimal? Money(JsonElement row, string name, string currency)
    {
        if (!row.TryGetProperty(name, out var money) || money.ValueKind != JsonValueKind.Object) return null;
        if (!Text(money, "CurrencyCode").Equals(currency, StringComparison.OrdinalIgnoreCase)) return null;
        return money.TryGetProperty("Amount", out var amount) && amount.ValueKind == JsonValueKind.Number && amount.TryGetDecimal(out var value) ? value : null;
    }

    private static string Text(JsonElement element, string name) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString() ?? "" : "";
}

public sealed class AmazonPriceService(AmazonService amazon, ActionLog log)
{
    /// <summary>How many catalogue hits are offered to the matcher, and how many accepted ones are priced.</summary>
    private const int CatalogPage = 10, MaxPriced = 5;

    /// <summary>True when a real (production) Amazon connection with a marketplace is configured.</summary>
    public bool Ready => !amazon.Options.Sandbox && amazon.Options.CanObtainToken && !string.IsNullOrWhiteSpace(amazon.Options.MarketplaceId);

    /// <param name="query">The item as words, e.g. its title.</param>
    /// <param name="used">Price second-hand offers instead of new ones.</param>
    /// <param name="accepts">Whether a catalogue title really is the item. Hits it rejects are never priced.</param>
    public async Task<AmazonPriceAnswer> LookupAsync(string query, bool used, Func<string, bool> accepts, CancellationToken ct = default)
    {
        if (!Ready) return new(AmazonPriceStatus.Unconfigured, [], []);
        var marketplace = Uri.EscapeDataString(amazon.Options.MarketplaceId.Trim());
        // `keywords` is a comma-delimited list, not a phrase.
        var words = query.Split([' ', ',', '\t', '\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Take(12);
        var keywords = Uri.EscapeDataString(string.Join(",", words));
        if (keywords.Length == 0) return new(AmazonPriceStatus.NoMatches, [], []);
        try
        {
            var (catalogStatus, catalog) = await GetAsync($"/catalog/2022-04-01/items?marketplaceIds={marketplace}&keywords={keywords}&includedData=summaries&pageSize={CatalogPage}", ct);
            if (catalogStatus != HttpStatusCode.OK) return Refused("catalog search", catalogStatus);
            var matches = AmazonPriceParser.CatalogMatches(catalog).Where(m => accepts(m.Title)).Take(MaxPriced).ToList();
            if (matches.Count == 0) return new(AmazonPriceStatus.NoMatches, [], []);

            // Two different rate-limit buckets, so they can go out together.
            var condition = used ? "Used" : "New";
            var featured = GetAsync($"/products/pricing/v0/competitivePrice?MarketplaceId={marketplace}&ItemType=Asin&Asins={string.Join(",", matches.Select(m => m.Asin))}", ct);
            var offers = GetAsync($"/products/pricing/v0/items/{matches[0].Asin}/offers?MarketplaceId={marketplace}&ItemCondition={condition}", ct);
            var (featuredStatus, featuredJson) = await featured;
            var (offersStatus, offersJson) = await offers;
            if (featuredStatus != HttpStatusCode.OK && offersStatus != HttpStatusCode.OK) return Refused("pricing", featuredStatus);

            var prices = new List<decimal>();
            if (featuredStatus == HttpStatusCode.OK) prices.AddRange(AmazonPriceParser.CompetitivePrices(featuredJson, used));
            if (offersStatus == HttpStatusCode.OK) prices.AddRange(AmazonPriceParser.OfferPrices(offersJson, used));
            prices = prices.Where(p => p > 0).Distinct().Order().ToList();
            return new(prices.Count == 0 ? AmazonPriceStatus.NoMatches : AmazonPriceStatus.Ok, prices, matches);
        }
        catch (Exception ex) when (ex is HttpRequestException or JsonException or InvalidOperationException or AmazonTokenException or TaskCanceledException && !ct.IsCancellationRequested)
        {
            log.Add("Warning", "Amazon price lookup failed", ex.GetType().Name);
            return new(AmazonPriceStatus.Unavailable, [], [], ex.GetType().Name);
        }

        AmazonPriceAnswer Refused(string what, HttpStatusCode status)
        {
            // 403 here is a missing role (Product Listing for the catalogue, Pricing for prices) or a dead grant.
            log.Add("Warning", "Amazon price lookup refused", $"{what}: HTTP {(int)status}");
            return new(AmazonPriceStatus.Unavailable, [], [], $"{what}: HTTP {(int)status}");
        }
    }

    private async Task<(HttpStatusCode Status, string Body)> GetAsync(string path, CancellationToken ct)
    {
        using var response = await amazon.SendAsync(HttpMethod.Get, path, cancellationToken: ct);
        return (response.StatusCode, await response.Content.ReadAsStringAsync(ct));
    }
}
