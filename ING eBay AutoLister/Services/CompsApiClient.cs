using System.Globalization;
using System.Net.Http.Headers;
using System.Text.Json;

namespace ING_eBay_AutoLister.Services;

/// <summary>
/// Recent eBay sold prices for one search term, over HTTP, from CompsAPI (api.compsapi.com).
/// </summary>
/// <remarks>
/// <para>
/// The preferred live source since 2026-12-20 (owner: "live searches using the new server I
/// have"). It answers the same question <see cref="OpenWebNinjaClient"/> does and hands back the
/// same <see cref="LiveCompsFetch"/>, so <see cref="LiveCompsLookup"/> — its cache, its per-account
/// allowance, its circuit breaker — and every caller above it are unchanged. What is better about
/// this source: the price on a Best Offer sale is the amount actually accepted rather than the
/// asking price the public sold page shows, the sale time is a real timestamp rather than a
/// caption to parse, and one call returns up to <see cref="RowsPerCall"/> sales instead of 25.
/// </para>
/// <para>
/// <b>Every word of the search must appear in a sale's title.</b> That is this API's rule, and it
/// is why a long photo-read title ("… Kit with Battery and Charger Yellow") can come back empty
/// for an item that sells every day. So an empty answer to a long search is asked once more on the
/// item's leading identifying words — the same cut <see cref="LiveSearchQuery.Widen"/> makes for a
/// live lot. The comps it brings back are still graded by <see cref="ComparableMatcher"/> against
/// the full title, so widening the search never widens what is believed.
/// </para>
/// <para>
/// The key is the owner's and is shared with the bulk collector. Nothing here decides whether a
/// call may be made — that is <see cref="LiveCompsBudget"/>, deliberately in front of it.
/// </para>
/// </remarks>
public sealed class CompsApiClient(IHttpClientFactory httpFactory, CredentialsStore credentials, ActionLog log)
{
    /// <summary>The sold-listings search.</summary>
    public const string BaseUrl = "https://api.compsapi.com/v1/sold";

    /// <summary>Sales asked for per call. One call is one request off the quota whatever its size.</summary>
    public const int RowsPerCall = 100;

    /// <summary>How far back a live lookup reads. Sold history older than this prices a different market.</summary>
    public const int Days = 90;

    /// <summary>The API answers in about a second; this is what "not answering" means.</summary>
    public static readonly TimeSpan Timeout = TimeSpan.FromSeconds(30);

    /// <summary>The owner's key, from configuration (<c>Credentials__CompsApiKey</c> on a server).</summary>
    private string ApiKey
    {
        get
        {
            var key = credentials.Get().CompsApiKey?.Trim() ?? "";
            // Accepts the key as it is written in an Authorization header, so pasting either form works.
            return key.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase) ? key[7..].Trim() : key;
        }
    }

    /// <summary>False when no key is configured — the lookup then falls back to the older source.</summary>
    public bool IsConfigured => ApiKey.Length > 0;

    /// <summary>
    /// Recent sold listings for <paramref name="query"/>. One call, or two when the first is empty
    /// and the search was long enough to be worth asking again on fewer words.
    /// </summary>
    public async Task<LiveCompsFetch> SearchSoldAsync(string query, int page = 1, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(query)) return LiveCompsFetch.Failed(0, "No search term.");
        if (!IsConfigured) return LiveCompsFetch.Failed(0, "No CompsAPI key is configured.");

        var first = await CallAsync(query.Trim(), page, ct);
        if (!first.Ok || first.Rows.Count > 0 || page > 1) return first;

        var wider = WiderQuery(query);
        if (wider is null) return first;

        var second = await CallAsync(wider, page, ct);
        // An empty first answer is still an answer. If the wider ask fails, the item is reported as
        // having no recent sales under its full name, which is what was actually learned.
        return second.Ok ? second : first;
    }

    /// <summary>
    /// The item's leading identifying words, or null when the search is already that short.
    /// </summary>
    public static string? WiderQuery(string query)
    {
        var terms = LiveSearchQuery.Build(query);
        var wider = LiveSearchQuery.Widen(terms)?.Query?.Trim();
        if (string.IsNullOrEmpty(wider)) return null;
        return wider.Equals(query.Trim(), StringComparison.OrdinalIgnoreCase) ? null : wider;
    }

    private async Task<LiveCompsFetch> CallAsync(string query, int page, CancellationToken ct)
    {
        // The API refuses a search over 300 characters outright.
        if (query.Length > 300) query = query[..300];

        // site=US: a US seller's price is what US buyers paid. best_offer=1: accepted-offer sales
        // carry the accepted price, and the row says so.
        var url = $"{BaseUrl}?q={Uri.EscapeDataString(query)}&days={Days}&size={RowsPerCall}" +
                  $"&site=US&best_offer=1&page={Math.Max(1, page)}";

        try
        {
            var http = httpFactory.CreateClient();
            http.Timeout = Timeout;

            using var request = new HttpRequestMessage(HttpMethod.Get, url);
            // A header, never a query parameter: the URL of a failed request ends up in logs.
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", ApiKey);

            using var response = await http.SendAsync(request, ct);
            var body = await response.Content.ReadAsStringAsync(ct);

            if (!response.IsSuccessStatusCode)
            {
                var detail = body.Length > 180 ? body[..180] : body;
                log.Add("Warning", "Live sold-comps API error (CompsAPI)",
                    $"HTTP {(int)response.StatusCode} for \"{query}\": {detail}");
                return LiveCompsFetch.Failed((int)response.StatusCode, $"HTTP {(int)response.StatusCode}: {detail}");
            }

            return Parse(body, (int)response.StatusCode);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            // A timeout arrives here as a TaskCanceledException with the caller's token unset.
            log.Add("Warning", "Live sold-comps API unreachable (CompsAPI)", $"\"{query}\": {ex.Message}");
            return LiveCompsFetch.Failed(0, ex.Message);
        }
    }

    /// <summary>Reads the API's envelope. Public so the parsing can be tested without a network.</summary>
    public static LiveCompsFetch Parse(string body, int status)
    {
        try
        {
            using var document = JsonDocument.Parse(body);
            var root = document.RootElement;

            if (root.ValueKind != JsonValueKind.Object ||
                !root.TryGetProperty("ok", out var ok) || ok.ValueKind != JsonValueKind.True)
            {
                var error = root.ValueKind == JsonValueKind.Object ? Text(root, "error") : "";
                return LiveCompsFetch.Failed(status,
                    error.Length > 0 ? "The API refused the search: " + error : "The API answered without ok:true.");
            }

            var rows = new List<LiveCompRow>();
            if (root.TryGetProperty("items", out var items) && items.ValueKind == JsonValueKind.Array)
                foreach (var item in items.EnumerateArray())
                {
                    var row = ToRow(item);
                    // No id means it cannot be deduplicated against what is stored; no price means
                    // there is nothing to learn from it.
                    if (row.ItemId.Length > 0 && row.Price is > 0m) rows.Add(row);
                }

            var total = root.TryGetProperty("count", out var c) && c.ValueKind == JsonValueKind.Number
                        && c.TryGetInt32(out var count) ? count : rows.Count;

            return new LiveCompsFetch(true, status, "", rows, total);
        }
        catch (Exception ex)
        {
            return LiveCompsFetch.Failed(status, "The API answer could not be read: " + ex.Message);
        }
    }

    /// <summary>One API item as a storable row.</summary>
    public static LiveCompRow ToRow(JsonElement item) => new()
    {
        ItemId    = Text(item, "item_id"),
        Title     = Text(item, "title"),
        Price     = Number(item, "price"),
        Shipping  = ShippingOf(item),
        Condition = ConditionOf(item),
        SoldDate  = SoldDateOf(item),
        ItemUrl   = Text(item, "url"),
        ImageUrl  = Text(item, "image"),
        RawJson   = item.GetRawText(),
    };

    /// <summary>
    /// A number when the buyer paid one, 0 when every sale on the listing shipped free, and null —
    /// not zero — when it is unknown. Treating unknown as free understates every comp it touches.
    /// </summary>
    public static decimal? ShippingOf(JsonElement item)
    {
        if (Number(item, "shipping_cost") is { } cost) return cost;
        return Number(item, "free_shipping_pct") is >= 100m ? 0m : null;
    }

    /// <summary>The sale date as ISO <c>yyyy-MM-dd</c>, or empty when the API sent none.</summary>
    public static string SoldDateOf(JsonElement item) =>
        DateTimeOffset.TryParse(Text(item, "last_sold"), CultureInfo.InvariantCulture,
            DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var sold)
            ? sold.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)
            : "";

    /// <summary>
    /// The API's condition word in the wording the stored sold listings use, so a condition-filtered
    /// read finds these rows. Empty when the API sent none — it only does on a condition-filtered search.
    /// </summary>
    public static string ConditionOf(JsonElement item) => Text(item, "condition").ToLowerInvariant() switch
    {
        "new"         => "Brand New",
        "open_box"    => "Open Box",
        "refurbished" => "Refurbished",
        "used"        => "Pre-Owned",
        "parts"       => "Parts Only",
        _             => "",
    };

    private static string Text(JsonElement item, string name) =>
        item.ValueKind == JsonValueKind.Object &&
        item.TryGetProperty(name, out var value) &&
        value.ValueKind == JsonValueKind.String
            ? value.GetString() ?? ""
            : "";

    private static decimal? Number(JsonElement item, string name) =>
        item.ValueKind == JsonValueKind.Object &&
        item.TryGetProperty(name, out var value) &&
        value.ValueKind == JsonValueKind.Number &&
        value.TryGetDecimal(out var number)
            ? number
            : null;
}
