using System.Net;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;

namespace ING_eBay_AutoLister.Services;

// ── Which Amazon product is this ──────────────────────────────────────────────────────────────
//
// An offer attaches to an ASIN, and this app will not guess one (AmazonOfferCheck: a guessed ASIN
// puts your price and your stock on somebody else's product). So the seller has to be SHOWN the
// candidates — title, brand, picture — and pick. This is the search that fetches them:
//
//   GET /catalog/2022-04-01/items?marketplaceIds=…&keywords=a,b,c          by words
//   GET /catalog/2022-04-01/items?marketplaceIds=…&identifiers=…&identifiersType=UPC   by barcode
//
// with includedData=summaries,images,productTypes. A read: nothing here changes anything on Amazon.
// Amazon allows about two of these a second for the whole seller account, so a 429 is answered
// plainly as "unavailable" and never retried in a loop.

/// <summary>One catalogue product a seller could attach an offer to.</summary>
/// <param name="ImageUrl">The main image, or empty when Amazon gave none.</param>
/// <param name="ProductType">Amazon's product type for it (e.g. <c>HEADPHONES</c>), or empty.</param>
public sealed record AmazonCatalogItem(string Asin, string Title, string Brand, string ImageUrl, string ProductType);

/// <param name="Status"><c>ok</c>, <c>none</c>, <c>unavailable</c> or <c>not_configured</c>.</param>
/// <param name="SearchedBy"><c>upc</c> or <c>query</c>: which of the two actually produced the answer.</param>
public sealed record AmazonCatalogAnswer(
    string Status, string Detail, IReadOnlyList<AmazonCatalogItem> Matches, string SearchedBy = "");

public static class AmazonCatalogStatus
{
    public const string Ok            = "ok";
    public const string None          = "none";
    public const string Unavailable   = "unavailable";
    public const string NotConfigured = "not_configured";
}

/// <summary>Reading and writing the catalogue search. Pure, so every shape is testable without Amazon.</summary>
public static class AmazonCatalogParser
{
    /// <summary>The most matches ever returned. Also the page size asked for.</summary>
    public const int MaxMatches = 10;

    /// <summary>
    /// The search answer as products, in Amazon's own relevance order.
    /// </summary>
    /// <remarks>
    /// Each of <c>summaries</c>, <c>images</c> and <c>productTypes</c> is an array with one entry per
    /// marketplace. The entry for the marketplace that was asked about is used when it is there, and
    /// the first one otherwise. A product with no ASIN or no title is left out: there is nothing to
    /// attach to in the first case and nothing for a person to recognise in the second.
    /// </remarks>
    public static List<AmazonCatalogItem> Items(string json, string marketplaceId = "")
    {
        var found = new List<AmazonCatalogItem>();
        using var doc = JsonDocument.Parse(json);
        if (doc.RootElement.ValueKind != JsonValueKind.Object ||
            !doc.RootElement.TryGetProperty("items", out var items) || items.ValueKind != JsonValueKind.Array)
            return found;

        foreach (var item in items.EnumerateArray())
        {
            if (found.Count >= MaxMatches) break;

            var asin = Text(item, "asin");
            if (asin.Length == 0) continue;

            var summary = ForMarketplace(item, "summaries", marketplaceId);
            var title   = summary is { } s ? Text(s, "itemName") : "";
            if (title.Length == 0) continue;

            var brand = summary is { } b ? Text(b, "brand") : "";
            var type  = ForMarketplace(item, "productTypes", marketplaceId) is { } t ? Text(t, "productType") : "";

            found.Add(new AmazonCatalogItem(asin, title, brand, MainImage(item, marketplaceId), type));
        }

        return found;
    }

    /// <summary>The MAIN image's link, or the first image there is, or empty.</summary>
    private static string MainImage(JsonElement item, string marketplaceId)
    {
        if (ForMarketplace(item, "images", marketplaceId) is not { } entry ||
            !entry.TryGetProperty("images", out var images) || images.ValueKind != JsonValueKind.Array)
            return "";

        var first = "";
        foreach (var image in images.EnumerateArray())
        {
            var link = Text(image, "link");
            if (link.Length == 0) continue;
            if (Text(image, "variant").Equals("MAIN", StringComparison.OrdinalIgnoreCase)) return link;
            if (first.Length == 0) first = link;
        }
        return first;
    }

    private static JsonElement? ForMarketplace(JsonElement item, string name, string marketplaceId)
    {
        if (item.ValueKind != JsonValueKind.Object ||
            !item.TryGetProperty(name, out var entries) || entries.ValueKind != JsonValueKind.Array)
            return null;

        JsonElement? first = null;
        foreach (var entry in entries.EnumerateArray())
        {
            if (entry.ValueKind != JsonValueKind.Object) continue;
            if (marketplaceId.Length > 0 && Text(entry, "marketplaceId").Equals(marketplaceId, StringComparison.Ordinal))
                return entry;
            first ??= entry;
        }
        return first;
    }

    /// <summary>
    /// Which identifier type a scanned barcode is, or null when it is not one Amazon can be asked about.
    /// </summary>
    /// <remarks>
    /// Decided by length, which is what distinguishes them: 12 digits is a UPC, 13 an EAN (a book's
    /// 978/979 ISBN-13 is one too), 8 an EAN-8, 14 a GTIN. Spaces and hyphens are how people type
    /// them and are dropped. Anything else is refused rather than padded or trimmed to fit — a
    /// barcode changed to make it searchable is a different product's barcode.
    /// </remarks>
    public static (string Digits, string Type)? Barcode(string? raw)
    {
        var digits = new string((raw ?? "").Where(c => c is not (' ' or '-')).ToArray());
        if (digits.Length == 0 || !digits.All(char.IsAsciiDigit)) return null;

        return digits.Length switch
        {
            12      => (digits, "UPC"),
            8 or 13 => (digits, "EAN"),
            14      => (digits, "GTIN"),
            _       => null,
        };
    }

    /// <summary>The words of a query the way <c>keywords</c> wants them: a comma-delimited list, twenty at most.</summary>
    public static string Keywords(string? query) =>
        string.Join(",", (query ?? "")
            .Split([' ', ',', '\t', '\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Take(20));

    private const string Root = "/catalog/2022-04-01/items";
    private const string IncludedData = "summaries,images,productTypes";

    public static string KeywordPath(string marketplaceId, string keywords) =>
        $"{Root}?marketplaceIds={Uri.EscapeDataString(marketplaceId)}" +
        $"&keywords={Uri.EscapeDataString(keywords)}&includedData={IncludedData}&pageSize={MaxMatches}";

    /// <remarks><c>identifiers</c> and <c>keywords</c> cannot go in the same request; Amazon refuses the pair.</remarks>
    public static string IdentifierPath(string marketplaceId, string digits, string type) =>
        $"{Root}?marketplaceIds={Uri.EscapeDataString(marketplaceId)}" +
        $"&identifiers={Uri.EscapeDataString(digits)}&identifiersType={Uri.EscapeDataString(type)}" +
        $"&includedData={IncludedData}&pageSize={MaxMatches}";

    private static string Text(JsonElement element, string name) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out var value) &&
        value.ValueKind == JsonValueKind.String ? value.GetString() ?? "" : "";
}

public sealed class AmazonCatalogService(AmazonService amazon, ActionLog log)
{
    /// <summary>
    /// True when a real (production) Amazon connection with a marketplace is configured. The sandbox
    /// counts as none, for the reason <see cref="AmazonPriceService.Ready"/> gives: it replays fixed
    /// luggage data whatever is asked, and a real-looking wrong product is worse than no product.
    /// </summary>
    public bool Ready =>
        !amazon.Options.Sandbox && amazon.Options.CanObtainToken && !string.IsNullOrWhiteSpace(amazon.Options.MarketplaceId);

    /// <summary>The marketplace a search is made in. Part of the key a cached answer is kept under.</summary>
    public string MarketplaceId => amazon.Options.MarketplaceId.Trim();

    /// <summary>
    /// Searches by barcode when one is given, and by words when it is not or when the barcode found nothing.
    /// </summary>
    /// <remarks>
    /// At most two requests, one after the other, and never a retry: a 429 from either is the answer.
    /// </remarks>
    public async Task<AmazonCatalogAnswer> SearchAsync(string? query, string? upc, CancellationToken ct = default)
    {
        if (!Ready)
            return new(AmazonCatalogStatus.NotConfigured,
                "Amazon's catalogue cannot be searched from here: there is no production Amazon connection.", []);

        var marketplace = amazon.Options.MarketplaceId.Trim();
        var keywords    = AmazonCatalogParser.Keywords(query);
        var barcodeText = (upc ?? "").Trim();
        var barcode     = AmazonCatalogParser.Barcode(barcodeText);

        if (barcodeText.Length > 0 && barcode is null && keywords.Length == 0)
            return new(AmazonCatalogStatus.None,
                "That is not a barcode Amazon can be searched by. A UPC is 12 digits and an EAN is 13.", [], "upc");

        if (barcode is null && keywords.Length == 0)
            return new(AmazonCatalogStatus.None, "Nothing to search for: give some words or a barcode.", []);

        try
        {
            if (barcode is { } code)
            {
                var byCode = await GetAsync(
                    AmazonCatalogParser.IdentifierPath(marketplace, code.Digits, code.Type), "upc", marketplace, ct);
                if (byCode.Status != AmazonCatalogStatus.None || keywords.Length == 0)
                    return byCode.Status == AmazonCatalogStatus.None
                        ? byCode with { Detail = "Amazon's catalogue has no product with that barcode." }
                        : byCode;
            }

            var byWords = await GetAsync(AmazonCatalogParser.KeywordPath(marketplace, keywords), "query", marketplace, ct);
            return byWords.Status == AmazonCatalogStatus.None
                ? byWords with { Detail = "Amazon's catalogue has no product matching those words." }
                : byWords;
        }
        catch (Exception ex) when (ex is HttpRequestException or JsonException or InvalidOperationException
                                       or AmazonTokenException or TaskCanceledException && !ct.IsCancellationRequested)
        {
            // The type only. An exception message here can quote a URL, and the URL names the marketplace.
            log.Add("Warning", "Amazon catalogue search failed", ex.GetType().Name);
            return new(AmazonCatalogStatus.Unavailable,
                "Amazon's catalogue could not be reached. Nothing is wrong with your search; try again in a moment.", []);
        }
    }

    private async Task<AmazonCatalogAnswer> GetAsync(string path, string searchedBy, string marketplace, CancellationToken ct)
    {
        using var response = await amazon.SendAsync(HttpMethod.Get, path, cancellationToken: ct);
        var body = await response.Content.ReadAsStringAsync(ct);

        if (response.StatusCode == HttpStatusCode.TooManyRequests)
        {
            log.Add("Warning", "Amazon catalogue search throttled", "HTTP 429");
            return new(AmazonCatalogStatus.Unavailable,
                "Amazon is limiting how often its catalogue can be searched right now. Wait a few seconds and search again.",
                [], searchedBy);
        }

        if (response.StatusCode != HttpStatusCode.OK)
        {
            // 403 here is a missing role (Product Listing) or a dead grant.
            log.Add("Warning", "Amazon catalogue search refused", $"HTTP {(int)response.StatusCode}");
            return new(AmazonCatalogStatus.Unavailable,
                $"Amazon did not answer the catalogue search (HTTP {(int)response.StatusCode}).", [], searchedBy);
        }

        var items = AmazonCatalogParser.Items(body, marketplace);
        return items.Count == 0
            ? new(AmazonCatalogStatus.None, "", [], searchedBy)
            : new(AmazonCatalogStatus.Ok,
                  $"{items.Count} product{(items.Count == 1 ? "" : "s")} from Amazon's catalogue. Pick the one that is exactly your item.",
                  items, searchedBy);
    }
}

/// <summary>
/// <c>GET /api/amazon/catalog?query=…&amp;upc=…</c> — the products an offer could attach to.
/// </summary>
/// <remarks>
/// Open to every signed-in user, like the Amazon price lookup: it reads Amazon's public catalogue and
/// nothing belonging to the seller account. It answers 200 with a status, like the rest of the Amazon
/// routes.
/// </remarks>
public static class AmazonCatalogEndpoints
{
    public const string Path = "/api/amazon/catalog";

    public static void Map(WebApplication app)
    {
        // Through AmazonReadLimits: a few minutes' shared cache, then the caller's own allowance.
        app.MapGet(Path, async (string? query, string? upc, AmazonCatalogService catalog, HttpContext context, CancellationToken ct) =>
            Results.Ok(Describe(await AmazonReadLimits.CatalogAsync(context, catalog, query, upc, ct))));
    }

    public static object Describe(AmazonCatalogAnswer answer) => new
    {
        status     = answer.Status,
        detail     = answer.Detail,
        searchedBy = answer.SearchedBy,
        matches    = answer.Matches.Select(m => new
        {
            asin        = m.Asin,
            title       = m.Title,
            brand       = m.Brand,
            imageUrl    = m.ImageUrl,
            productType = m.ProductType,
        }),
    };
}
