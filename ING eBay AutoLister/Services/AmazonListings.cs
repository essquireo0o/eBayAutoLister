using System.Globalization;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using ING_eBay_AutoLister.Models;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.Data.Sqlite;

namespace ING_eBay_AutoLister.Services;

// ── The seller's Amazon listings, as this app knows them ──────────────────────────────────────
//
// Three parts:
//
//   1. A local record of every submission sent to Amazon through this app (table amazon_listings,
//      one row per user and SKU). Written when a submission is sent, updated whenever Amazon's
//      state for the SKU is read. It is what makes a list possible at all: Amazon is only asked
//      about SKUs this app put there.
//
//   2. GET /api/amazon/listings: that record merged with what Amazon says now. Listings Items API
//      2021-08-01 searchListingsItems (GET /listings/2021-08-01/items/{sellerId}, identifiers of
//      type SKU, at most 20 a call) is asked first. Amazon's role table for it is the same as for
//      getListingsItem and putListingsItem, which this app already uses. If Amazon refuses the
//      search, or a SKU is missing from its answer, getListingsItem is asked per SKU, paced.
//
//   3. Changing a price or a quantity (patchListingsItem) and removing a listing
//      (deleteListingsItem). These are real writes. They pass the same owner gate and the same
//      production agreement as a submission, and only ever touch a SKU in the caller's own record.
//
// Wording follows the submit path: what Amazon accepted is "submitted, awaiting Amazon". Amazon's
// own status words are passed through, never translated into a claim.

/// <summary>One row of the local record.</summary>
/// <param name="AmazonState">Empty until Amazon has been asked; then <c>ok</c> or <c>not_found</c>.</param>
/// <param name="PendingKind">Empty, or <c>price</c>, <c>quantity</c> or <c>remove</c>: a change Amazon accepted and has not yet shown.</param>
public sealed record AmazonListingRecord(
    long UserId, string Sku, string Asin, string Title, decimal? Price, string Currency, int? Quantity,
    string Condition, string ProductType, string Kind, string SubmissionId, string SubmittedAt,
    IReadOnlyList<string> Statuses, string AmazonState, IReadOnlyList<AmazonSubmissionIssue> Issues, string StateAt,
    string PendingKind, string PendingValue, string PendingAt, string ImageUrl);

/// <summary>What Amazon said about one SKU, read from a search result or a single read.</summary>
public sealed record AmazonListingSnapshot(
    string Sku, bool Found, string Asin, string Title, string ProductType, string Condition,
    IReadOnlyList<string> Statuses, decimal? Price, string Currency, int? Quantity,
    IReadOnlyList<AmazonSubmissionIssue> Issues, string ImageUrl)
{
    public static AmazonListingSnapshot Missing(string sku) =>
        new(sku, false, "", "", "", "", [], null, "", null, [], "");
}

/// <summary>
/// The record itself: table <c>amazon_listings</c> in the app database.
/// </summary>
/// <remarks>
/// Additive: one <c>CREATE TABLE IF NOT EXISTS</c>, no change to any existing table. The table has
/// a <c>user_id</c> column, so deleting an account removes its rows (see <see cref="AccountDeletion"/>).
/// </remarks>
public sealed class AmazonListingStore
{
    /// <summary>The most rows one list shows. Newest first.</summary>
    public const int MaxListed = 100;

    private readonly string _databasePath;
    private readonly object _gate = new();

    public Func<DateTimeOffset> Clock { get; set; } = () => DateTimeOffset.UtcNow;

    public AmazonListingStore(ListingDatabase database) : this(database.DatabasePath) { }

    public AmazonListingStore(string databasePath)
    {
        _databasePath = databasePath;

        using var connection = Open();
        using var create = connection.CreateCommand();
        create.CommandText = """
            CREATE TABLE IF NOT EXISTS amazon_listings (
                user_id         INTEGER NOT NULL,
                sku             TEXT    NOT NULL,
                asin            TEXT    NOT NULL DEFAULT '',
                title           TEXT    NOT NULL DEFAULT '',
                price           TEXT    NOT NULL DEFAULT '',
                currency        TEXT    NOT NULL DEFAULT '',
                quantity        INTEGER NULL,
                condition       TEXT    NOT NULL DEFAULT '',
                product_type    TEXT    NOT NULL DEFAULT '',
                kind            TEXT    NOT NULL DEFAULT '',
                submission_id   TEXT    NOT NULL DEFAULT '',
                submitted_at    TEXT    NOT NULL,
                amazon_statuses TEXT    NOT NULL DEFAULT '',
                amazon_state    TEXT    NOT NULL DEFAULT '',
                issues_json     TEXT    NOT NULL DEFAULT '[]',
                state_at        TEXT    NOT NULL DEFAULT '',
                pending_kind    TEXT    NOT NULL DEFAULT '',
                pending_value   TEXT    NOT NULL DEFAULT '',
                pending_at      TEXT    NOT NULL DEFAULT '',
                image_url       TEXT    NOT NULL DEFAULT '',
                hidden_at       TEXT    NOT NULL DEFAULT '',
                PRIMARY KEY (user_id, sku)
            );
            """;
        create.ExecuteNonQuery();
    }

    private string Now() => Clock().UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture);

    /// <summary>
    /// A submission was sent for this SKU. A second submission at the same SKU replaces the first on
    /// Amazon, so it replaces the row here too.
    /// </summary>
    public void NoteSubmission(long userId, string sku, string asin, string title, decimal? price, string currency,
        int? quantity, string condition, string productType, string kind, string submissionId)
    {
        sku = (sku ?? "").Trim();
        if (sku.Length == 0) return;

        lock (_gate)
        {
            using var connection = Open();
            using var write = connection.CreateCommand();
            write.CommandText = """
                INSERT INTO amazon_listings
                    (user_id, sku, asin, title, price, currency, quantity, condition, product_type, kind, submission_id, submitted_at)
                VALUES (@user, @sku, @asin, @title, @price, @currency, @quantity, @condition, @type, @kind, @submission, @at)
                ON CONFLICT(user_id, sku) DO UPDATE SET
                    asin = excluded.asin, title = excluded.title, price = excluded.price, currency = excluded.currency,
                    quantity = excluded.quantity, condition = excluded.condition, product_type = excluded.product_type,
                    kind = excluded.kind, submission_id = excluded.submission_id, submitted_at = excluded.submitted_at,
                    amazon_statuses = '', amazon_state = '', issues_json = '[]', state_at = '',
                    pending_kind = '', pending_value = '', pending_at = '', hidden_at = '';
                """;
            write.Parameters.AddWithValue("@user", userId);
            write.Parameters.AddWithValue("@sku", sku);
            write.Parameters.AddWithValue("@asin", (asin ?? "").Trim().ToUpperInvariant());
            write.Parameters.AddWithValue("@title", Cut((title ?? "").Trim(), 500));
            write.Parameters.AddWithValue("@price", Money(price));
            write.Parameters.AddWithValue("@currency", (currency ?? "").Trim());
            write.Parameters.AddWithValue("@quantity", quantity is { } q ? q : DBNull.Value);
            write.Parameters.AddWithValue("@condition", (condition ?? "").Trim());
            write.Parameters.AddWithValue("@type", (productType ?? "").Trim());
            write.Parameters.AddWithValue("@kind", kind ?? "");
            write.Parameters.AddWithValue("@submission", submissionId ?? "");
            write.Parameters.AddWithValue("@at", Now());
            write.ExecuteNonQuery();
        }
    }

    /// <summary>
    /// What Amazon said about a SKU just now. Does nothing for a SKU that is not in this user's record.
    /// </summary>
    /// <remarks>
    /// Only what Amazon actually gave overwrites what was recorded: a blank title or a missing price
    /// leaves the recorded one alone. A change that was waiting is cleared once Amazon shows it, and
    /// a listing whose removal was waiting is taken off the list once Amazon no longer has it.
    /// </remarks>
    public void NoteState(long userId, AmazonListingSnapshot seen, bool carriesOffer = true)
    {
        lock (_gate)
        {
            using var connection = Open();
            if (Read(connection, userId, seen.Sku, includeHidden: true) is not { } row) return;

            var pendingKind = row.PendingKind;
            var hide = false;
            if (!seen.Found)
            {
                if (pendingKind == "remove") { pendingKind = ""; hide = true; }
            }
            else if (carriesOffer)
            {
                if (pendingKind == "price" && seen.Price is { } p && Money(p) == row.PendingValue) pendingKind = "";
                if (pendingKind == "quantity" && seen.Quantity is { } q &&
                    q.ToString(CultureInfo.InvariantCulture) == row.PendingValue) pendingKind = "";
            }

            using var write = connection.CreateCommand();
            write.CommandText = """
                UPDATE amazon_listings SET
                    asin = @asin, title = @title, price = @price, currency = @currency, quantity = @quantity,
                    condition = @condition, product_type = @type, image_url = @image,
                    amazon_statuses = @statuses, amazon_state = @state, issues_json = @issues, state_at = @at,
                    pending_kind = @pendingKind,
                    pending_value = CASE WHEN @pendingKind = '' THEN '' ELSE pending_value END,
                    pending_at    = CASE WHEN @pendingKind = '' THEN '' ELSE pending_at END,
                    hidden_at     = CASE WHEN @hide = 1 THEN @at ELSE hidden_at END
                WHERE user_id = @user AND sku = @sku;
                """;
            write.Parameters.AddWithValue("@asin", Or(seen.Asin, row.Asin));
            write.Parameters.AddWithValue("@title", Cut(Or(seen.Title, row.Title), 500));
            write.Parameters.AddWithValue("@price", seen.Found && carriesOffer && seen.Price is { } price ? Money(price) : Money(row.Price));
            write.Parameters.AddWithValue("@currency", Or(seen.Currency, row.Currency));
            write.Parameters.AddWithValue("@quantity",
                seen.Found && carriesOffer && seen.Quantity is { } quantity ? quantity : row.Quantity is { } old ? old : DBNull.Value);
            write.Parameters.AddWithValue("@condition", Or(seen.Condition, row.Condition));
            write.Parameters.AddWithValue("@type", Or(seen.ProductType, row.ProductType));
            write.Parameters.AddWithValue("@image", Or(seen.ImageUrl, row.ImageUrl));
            write.Parameters.AddWithValue("@statuses", string.Join(",", seen.Statuses));
            write.Parameters.AddWithValue("@state", seen.Found ? "ok" : "not_found");
            write.Parameters.AddWithValue("@issues", IssuesJson(seen.Issues));
            write.Parameters.AddWithValue("@at", Now());
            write.Parameters.AddWithValue("@pendingKind", pendingKind);
            write.Parameters.AddWithValue("@hide", hide ? 1 : 0);
            write.Parameters.AddWithValue("@user", userId);
            write.Parameters.AddWithValue("@sku", seen.Sku);
            write.ExecuteNonQuery();
        }
    }

    /// <summary>Amazon accepted a change for this SKU and has not shown it yet.</summary>
    public void NotePending(long userId, string sku, string kind, string value)
    {
        lock (_gate)
        {
            using var connection = Open();
            using var write = connection.CreateCommand();
            write.CommandText = """
                UPDATE amazon_listings SET pending_kind = @kind, pending_value = @value, pending_at = @at
                WHERE user_id = @user AND sku = @sku;
                """;
            write.Parameters.AddWithValue("@kind", kind);
            write.Parameters.AddWithValue("@value", value);
            write.Parameters.AddWithValue("@at", Now());
            write.Parameters.AddWithValue("@user", userId);
            write.Parameters.AddWithValue("@sku", sku);
            write.ExecuteNonQuery();
        }
    }

    /// <summary>Takes a row off the list. The row is kept, hidden. Nothing is sent anywhere.</summary>
    public bool Hide(long userId, string sku)
    {
        lock (_gate)
        {
            using var connection = Open();
            using var write = connection.CreateCommand();
            write.CommandText = "UPDATE amazon_listings SET hidden_at = @at WHERE user_id = @user AND sku = @sku AND hidden_at = '';";
            write.Parameters.AddWithValue("@at", Now());
            write.Parameters.AddWithValue("@user", userId);
            write.Parameters.AddWithValue("@sku", sku);
            return write.ExecuteNonQuery() > 0;
        }
    }

    public AmazonListingRecord? Find(long userId, string sku)
    {
        lock (_gate)
        {
            using var connection = Open();
            return Read(connection, userId, (sku ?? "").Trim(), includeHidden: false);
        }
    }

    /// <summary>This user's rows, newest submission first, at most <see cref="MaxListed"/>.</summary>
    public List<AmazonListingRecord> List(long userId)
    {
        lock (_gate)
        {
            using var connection = Open();
            using var read = connection.CreateCommand();
            read.CommandText = $"""
                SELECT {Columns} FROM amazon_listings
                WHERE user_id = @user AND hidden_at = ''
                ORDER BY submitted_at DESC, sku ASC LIMIT {MaxListed};
                """;
            read.Parameters.AddWithValue("@user", userId);

            var rows = new List<AmazonListingRecord>();
            using var reader = read.ExecuteReader();
            while (reader.Read()) rows.Add(Row(reader));
            return rows;
        }
    }

    private const string Columns =
        "user_id, sku, asin, title, price, currency, quantity, condition, product_type, kind, submission_id, " +
        "submitted_at, amazon_statuses, amazon_state, issues_json, state_at, pending_kind, pending_value, pending_at, image_url";

    private static AmazonListingRecord? Read(SqliteConnection connection, long userId, string sku, bool includeHidden)
    {
        using var read = connection.CreateCommand();
        read.CommandText = $"SELECT {Columns} FROM amazon_listings WHERE user_id = @user AND sku = @sku" +
                           (includeHidden ? ";" : " AND hidden_at = '';");
        read.Parameters.AddWithValue("@user", userId);
        read.Parameters.AddWithValue("@sku", sku);
        using var reader = read.ExecuteReader();
        return reader.Read() ? Row(reader) : null;
    }

    private static AmazonListingRecord Row(SqliteDataReader r) => new(
        r.GetInt64(0), r.GetString(1), r.GetString(2), r.GetString(3),
        decimal.TryParse(r.GetString(4), NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var price) ? price : null,
        r.GetString(5), r.IsDBNull(6) ? null : r.GetInt32(6), r.GetString(7), r.GetString(8), r.GetString(9), r.GetString(10),
        r.GetString(11),
        r.GetString(12).Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries),
        r.GetString(13), AmazonIssueReader.Parse("{\"issues\":" + r.GetString(14) + "}"), r.GetString(15),
        r.GetString(16), r.GetString(17), r.GetString(18), r.GetString(19));

    private static string IssuesJson(IReadOnlyList<AmazonSubmissionIssue> issues) =>
        JsonSerializer.Serialize(issues.Take(50).Select(i => new
        {
            code = i.Code, message = i.Message, severity = i.Severity, attributeNames = i.AttributeNames,
        }));

    public static string Money(decimal? value) =>
        value is { } v ? v.ToString("0.00", CultureInfo.InvariantCulture) : "";

    private static string Or(string? value, string fallback) => string.IsNullOrWhiteSpace(value) ? fallback : value.Trim();

    private static string Cut(string value, int max) => value.Length <= max ? value : value[..max];

    private SqliteConnection Open()
    {
        var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = _databasePath }.ToString());
        connection.Open();
        return connection;
    }
}

// ── Reading Amazon ────────────────────────────────────────────────────────────────────────────

/// <summary>Paths and parsing for the list. Pure.</summary>
public static class AmazonListingsRead
{
    /// <summary>Amazon's limit on <c>identifiers</c> and on <c>pageSize</c> for searchListingsItems.</summary>
    public const int SearchPageSize = 20;

    /// <summary>Summary, issues, the current offer price and the current stock.</summary>
    public const string IncludedData = "summaries,issues,offers,fulfillmentAvailability";

    private const string Root = $"/listings/{AmazonListingsApi.Version}/items";

    /// <summary>searchListingsItems for a set of SKUs. A SKU holding a comma cannot go in this list; see <see cref="Searchable"/>.</summary>
    public static string SearchPath(string sellerId, string marketplaceId, IEnumerable<string> skus) =>
        $"{Root}/{Uri.EscapeDataString(sellerId ?? "")}" +
        $"?marketplaceIds={Uri.EscapeDataString(marketplaceId ?? "")}" +
        $"&issueLocale={Uri.EscapeDataString(AmazonListingsApi.IssueLocale)}" +
        $"&includedData={Uri.EscapeDataString(IncludedData)}" +
        $"&identifiers={string.Join(",", skus.Select(Uri.EscapeDataString))}" +
        "&identifiersType=SKU" +
        $"&pageSize={SearchPageSize}";

    /// <summary>getListingsItem for one SKU, with the offer and stock as well as the summary.</summary>
    public static string ItemPath(string sellerId, string sku, string marketplaceId) =>
        $"{Root}/{Uri.EscapeDataString(sellerId ?? "")}/{Uri.EscapeDataString(sku ?? "")}" +
        $"?marketplaceIds={Uri.EscapeDataString(marketplaceId ?? "")}" +
        $"&includedData={Uri.EscapeDataString(IncludedData)}" +
        $"&issueLocale={Uri.EscapeDataString(AmazonListingsApi.IssueLocale)}";

    /// <summary>The identifiers list is comma separated, so a SKU with a comma in it is read on its own instead.</summary>
    public static bool Searchable(string sku) => !sku.Contains(',');

    /// <summary>The items of a search answer, or null when the body is not one.</summary>
    public static List<AmazonListingSnapshot>? SearchItems(string json, string marketplaceId)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.ValueKind != JsonValueKind.Object ||
                !doc.RootElement.TryGetProperty("items", out var items) || items.ValueKind != JsonValueKind.Array)
                return null;

            var found = new List<AmazonListingSnapshot>();
            foreach (var item in items.EnumerateArray())
                if (Item(item, marketplaceId, "") is { } snapshot) found.Add(snapshot);
            return found;
        }
        catch (JsonException) { return null; }
    }

    /// <summary>One getListingsItem answer, or null when the body is not an item.</summary>
    public static AmazonListingSnapshot? SingleItem(string json, string marketplaceId, string fallbackSku)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            return Item(doc.RootElement, marketplaceId, fallbackSku);
        }
        catch (JsonException) { return null; }
    }

    private static AmazonListingSnapshot? Item(JsonElement item, string marketplaceId, string fallbackSku)
    {
        if (item.ValueKind != JsonValueKind.Object) return null;

        var sku = AmazonIssueReader.Str(item, "sku");
        if (sku.Length == 0) sku = fallbackSku;
        if (sku.Length == 0) return null;

        string asin = "", title = "", type = "", condition = "", image = "";
        var statuses = new List<string>();
        if (ForMarketplace(item, "summaries", marketplaceId) is { } summary)
        {
            asin      = AmazonIssueReader.Str(summary, "asin");
            title     = AmazonIssueReader.Str(summary, "itemName");
            type      = AmazonIssueReader.Str(summary, "productType");
            condition = AmazonIssueReader.Str(summary, "conditionType");
            if (summary.TryGetProperty("mainImage", out var main) && main.ValueKind == JsonValueKind.Object)
                image = AmazonIssueReader.Str(main, "link");
            if (summary.TryGetProperty("status", out var list) && list.ValueKind == JsonValueKind.Array)
                foreach (var s in list.EnumerateArray())
                    if (s.ValueKind == JsonValueKind.String && s.GetString() is { Length: > 0 } word) statuses.Add(word);
        }

        // The ordinary consumer offer. A business (B2B) price is a different price and is not shown as this one.
        decimal? price = null;
        var currency = "";
        if (item.TryGetProperty("offers", out var offers) && offers.ValueKind == JsonValueKind.Array)
            foreach (var offer in offers.EnumerateArray())
            {
                if (offer.ValueKind != JsonValueKind.Object) continue;
                if (!AmazonIssueReader.Str(offer, "offerType").Equals("B2C", StringComparison.OrdinalIgnoreCase)) continue;
                var market = AmazonIssueReader.Str(offer, "marketplaceId");
                if (market.Length > 0 && marketplaceId.Length > 0 && market != marketplaceId) continue;
                if (!offer.TryGetProperty("price", out var money) || money.ValueKind != JsonValueKind.Object) continue;

                price    = Decimal(money, "amount");
                currency = AmazonIssueReader.Str(money, "currencyCode");
                if (currency.Length == 0) currency = AmazonIssueReader.Str(money, "currency");
                break;
            }

        // Stock the seller ships. An Amazon-fulfilled channel is Amazon's count, not one this app sets.
        int? quantity = null;
        if (item.TryGetProperty("fulfillmentAvailability", out var stock) && stock.ValueKind == JsonValueKind.Array)
            foreach (var entry in stock.EnumerateArray())
            {
                if (entry.ValueKind != JsonValueKind.Object) continue;
                if (AmazonIssueReader.Str(entry, "fulfillmentChannelCode") != AmazonOfferPayload.SellerFulfilled) continue;
                if (entry.TryGetProperty("quantity", out var q) && q.ValueKind == JsonValueKind.Number && q.TryGetInt32(out var n))
                    quantity = n;
                break;
            }

        return new(sku, true, asin, title, type, condition, statuses, price, currency, quantity,
            AmazonIssueReader.Parse(item.GetRawText()), image);
    }

    private static JsonElement? ForMarketplace(JsonElement item, string name, string marketplaceId)
    {
        if (!item.TryGetProperty(name, out var list) || list.ValueKind != JsonValueKind.Array) return null;

        JsonElement? first = null;
        foreach (var entry in list.EnumerateArray())
        {
            if (entry.ValueKind != JsonValueKind.Object) continue;
            first ??= entry;
            if (AmazonIssueReader.Str(entry, "marketplaceId") == marketplaceId) return entry;
        }
        return first;
    }

    /// <summary>Amazon writes money amounts as strings; older answers use numbers. Both are read.</summary>
    private static decimal? Decimal(JsonElement parent, string name)
    {
        if (!parent.TryGetProperty(name, out var value)) return null;
        if (value.ValueKind == JsonValueKind.Number && value.TryGetDecimal(out var number)) return number;
        return value.ValueKind == JsonValueKind.String &&
               decimal.TryParse(value.GetString(), NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var parsed)
            ? parsed : null;
    }
}

/// <summary>The bodies of the two changes. Amazon's own documented shapes, nothing added.</summary>
public static class AmazonListingPatch
{
    /// <summary>
    /// Changes <c>our_price</c> and nothing else on the consumer offer.
    /// </summary>
    /// <remarks>
    /// The shape of Amazon's "Manage purchasable offer" example: product type <c>PRODUCT</c>, op
    /// <c>merge</c> on <c>/attributes/purchasable_offer</c>, selectors currency, audience and
    /// marketplace. A merge leaves a sale price or a minimum price that is already there alone.
    /// </remarks>
    public static JsonObject Price(decimal price, string marketplaceId) => Body("/attributes/purchasable_offer", new JsonObject
    {
        ["currency"]       = AmazonOfferPayload.DefaultCurrency,
        ["audience"]       = AmazonOfferPayload.ConsumerAudience,
        ["marketplace_id"] = marketplaceId,
        ["our_price"]      = new JsonArray
        {
            new JsonObject { ["schedule"] = new JsonArray { new JsonObject { ["value_with_tax"] = price } } },
        },
    });

    /// <summary>Changes the quantity the seller ships (<c>DEFAULT</c> channel). Amazon's "Merge a listing" example.</summary>
    public static JsonObject Quantity(int quantity) => Body("/attributes/fulfillment_availability", new JsonObject
    {
        ["fulfillment_channel_code"] = AmazonOfferPayload.SellerFulfilled,
        ["quantity"]                 = quantity,
    });

    private static JsonObject Body(string path, JsonObject value) => new()
    {
        ["productType"] = AmazonOfferPayload.GenericProductType,
        ["patches"]     = new JsonArray
        {
            new JsonObject { ["op"] = "merge", ["path"] = path, ["value"] = new JsonArray { value } },
        },
    };
}

// ── The list ──────────────────────────────────────────────────────────────────────────────────

/// <param name="Fresh">Amazon was asked about this SKU in this request and answered.</param>
public sealed record AmazonListedItem(AmazonListingRecord Record, bool Fresh);

/// <param name="Status"><c>ok</c>, <c>partial</c> (some rows are from the record only), <c>unavailable</c> (none could be refreshed) or <c>not_configured</c>.</param>
/// <param name="Source"><c>search</c>, <c>per_sku</c>, <c>search+per_sku</c> or <c>record</c>.</param>
public sealed record AmazonListingsAnswer(string Status, string Message, string Source, string CheckedAt, IReadOnlyList<AmazonListedItem> Listings);

public sealed class AmazonListingChange
{
    public string Sku { get; set; } = "";
    public decimal? Price { get; set; }
    public int? Quantity { get; set; }
}

public sealed class AmazonListingsService(AmazonService amazon, AmazonListingStore store, ActionLog log)
{
    /// <summary>The pause between two requests to Amazon inside one list.</summary>
    public static readonly TimeSpan Pace = TimeSpan.FromMilliseconds(400);

    /// <summary>The most single-SKU reads one list makes. The rest stay as recorded until the next refresh.</summary>
    public const int MaxSingleReads = 20;

    /// <summary>How the pause is taken. Replaced in tests.</summary>
    public Func<TimeSpan, CancellationToken, Task> Wait { get; set; } = Task.Delay;

    public AmazonListingStore Store => store;

    /// <summary>The record merged with what Amazon says now. Reads only.</summary>
    public async Task<AmazonListingsAnswer> ListAsync(long userId, CancellationToken ct = default)
    {
        var at = store.Clock().UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture);
        var rows = store.List(userId);

        if (rows.Count == 0)
            return new("ok", "Nothing has been submitted to Amazon from this app yet.", "record", at, []);

        var options = amazon.Options;
        if (options.CallProblem is { } problem)
            return new("not_configured", "Amazon could not be asked, so this is what was recorded. " + problem.Reason,
                "record", at, rows.Select(r => new AmazonListedItem(r, false)).ToList());

        var marketplace = options.MarketplaceId.Trim();
        var refreshed = new HashSet<string>(StringComparer.Ordinal);
        var single = rows.Where(r => !AmazonListingsRead.Searchable(r.Sku)).Select(r => r.Sku).ToList();
        var usedSearch = false;
        var usedSingle = false;
        var stopped = "";
        var asked = 0;

        async Task PauseAsync() { if (asked++ > 0) await Wait(Pace, ct); }

        try
        {
            // 1. searchListingsItems, twenty SKUs a call.
            var searchable = rows.Where(r => AmazonListingsRead.Searchable(r.Sku)).Select(r => r.Sku).ToList();
            var searchRefused = false;
            for (var i = 0; i < searchable.Count && stopped.Length == 0; i += AmazonListingsRead.SearchPageSize)
            {
                var chunk = searchable.Skip(i).Take(AmazonListingsRead.SearchPageSize).ToList();
                if (searchRefused) { single.AddRange(chunk); continue; }

                await PauseAsync();
                using var response = await amazon.SendAsync(HttpMethod.Get,
                    AmazonListingsRead.SearchPath(options.SellerId.Trim(), marketplace, chunk), cancellationToken: ct);
                var body = await response.Content.ReadAsStringAsync(ct);

                if (response.StatusCode == HttpStatusCode.TooManyRequests) { stopped = "Amazon is limiting requests right now."; break; }

                // Amazon will not run the search for this application (or does not know the operation):
                // every SKU is read on its own instead.
                if (response.StatusCode is HttpStatusCode.Forbidden or HttpStatusCode.NotFound or HttpStatusCode.BadRequest)
                {
                    log.Add("Warning", "Amazon listings search refused", $"HTTP {(int)response.StatusCode}; reading each SKU instead");
                    searchRefused = true;
                    single.AddRange(chunk);
                    continue;
                }

                if (response.StatusCode != HttpStatusCode.OK ||
                    AmazonListingsRead.SearchItems(body, marketplace) is not { } items)
                {
                    log.Add("Warning", "Amazon listings search failed", $"HTTP {(int)response.StatusCode}");
                    stopped = $"Amazon did not answer the listings search (HTTP {(int)response.StatusCode}).";
                    break;
                }

                usedSearch = true;
                foreach (var item in items.Where(item => chunk.Contains(item.Sku)))
                {
                    store.NoteState(userId, item);
                    refreshed.Add(item.Sku);
                }

                // Not in the search answer is not proof of absence: a new listing can take a while to
                // reach the search. Each missing SKU is asked about directly.
                single.AddRange(chunk.Where(sku => !refreshed.Contains(sku)));
            }

            // 2. getListingsItem for whatever is left, paced, up to a limit.
            foreach (var sku in single.Take(MaxSingleReads))
            {
                if (stopped.Length > 0) break;

                await PauseAsync();
                using var response = await amazon.SendAsync(HttpMethod.Get,
                    AmazonListingsRead.ItemPath(options.SellerId.Trim(), sku, marketplace), cancellationToken: ct);
                var body = await response.Content.ReadAsStringAsync(ct);

                if (response.StatusCode == HttpStatusCode.TooManyRequests) { stopped = "Amazon is limiting requests right now."; break; }

                if (response.StatusCode == HttpStatusCode.NotFound)
                {
                    usedSingle = true;
                    store.NoteState(userId, AmazonListingSnapshot.Missing(sku));
                    refreshed.Add(sku);
                    continue;
                }

                if (response.StatusCode != HttpStatusCode.OK ||
                    AmazonListingsRead.SingleItem(body, marketplace, sku) is not { } item)
                {
                    log.Add("Warning", "Amazon listing read failed", $"HTTP {(int)response.StatusCode}");
                    stopped = $"Amazon did not answer for every listing (HTTP {(int)response.StatusCode}).";
                    break;
                }

                usedSingle = true;
                store.NoteState(userId, item with { Sku = sku });
                refreshed.Add(sku);
            }
        }
        catch (Exception ex) when (ex is HttpRequestException or JsonException or InvalidOperationException or AmazonTokenException ||
                                   ex is TaskCanceledException && !ct.IsCancellationRequested)
        {
            // The type only: a message here can quote a URL, and the URL names the seller.
            log.Add("Warning", "Amazon listings read failed", ex.GetType().Name);
            stopped = "Amazon could not be reached.";
        }

        // Read again: the refresh may have cleared a waiting change or taken a removed listing off the list.
        var listed = store.List(userId).Select(r => new AmazonListedItem(r, refreshed.Contains(r.Sku))).ToList();
        var stale = rows.Count - refreshed.Count;

        var source = usedSearch && usedSingle ? "search+per_sku" : usedSearch ? "search" : usedSingle ? "per_sku" : "record";
        var (status, message) =
            stale == 0            ? ("ok", "") :
            refreshed.Count == 0  ? ("unavailable", (stopped.Length > 0 ? stopped + " " : "") + "This is what was recorded the last time Amazon answered.") :
                                    ("partial", (stopped.Length > 0 ? stopped + " " : "") +
                                                $"{stale} of {rows.Count} could not be refreshed and show what was recorded. Refresh to ask again.");

        return new(status, message, source, at, listed);
    }

    // ── Changes. Real writes. ─────────────────────────────────────────────────

    public Task<AmazonSubmission> ChangePriceAsync(long userId, AmazonListingChange change, CancellationToken ct = default)
    {
        if (change.Price is not { } price || price <= 0m || decimal.Round(price, 2) != price)
            return Task.FromResult(Blocked(change.Sku, "Not sent. Give a price above zero with at most two decimal places, such as 24.99."));

        return ChangeAsync(userId, change.Sku, HttpMethod.Patch,
            AmazonListingPatch.Price(price, Marketplace()), "price", AmazonListingStore.Money(price),
            "Price change submitted, awaiting Amazon.", ct);
    }

    public Task<AmazonSubmission> ChangeQuantityAsync(long userId, AmazonListingChange change, CancellationToken ct = default)
    {
        if (change.Quantity is not { } quantity || quantity < 0)
            return Task.FromResult(Blocked(change.Sku, "Not sent. Give a quantity of zero or more."));

        return ChangeAsync(userId, change.Sku, HttpMethod.Patch,
            AmazonListingPatch.Quantity(quantity), "quantity", quantity.ToString(CultureInfo.InvariantCulture),
            "Quantity change submitted, awaiting Amazon.", ct);
    }

    public Task<AmazonSubmission> RemoveAsync(long userId, string? sku, CancellationToken ct = default) =>
        ChangeAsync(userId, sku, HttpMethod.Delete, null, "remove", "", "Removal submitted, awaiting Amazon.", ct);

    /// <summary>Takes a row Amazon has no listing for off the list. Sends nothing to Amazon.</summary>
    public (bool Done, string Message) Forget(long userId, string? sku)
    {
        if (store.Find(userId, sku ?? "") is not { } row)
            return (false, "That SKU is not in your list.");
        if (row.AmazonState != "not_found")
            return (false, "Amazon still has a listing at this SKU, or has not been asked yet. Use Remove to take it off Amazon.");

        store.Hide(userId, row.Sku);
        return (true, "Taken off your list. Nothing was sent to Amazon.");
    }

    private string Marketplace() =>
        string.IsNullOrWhiteSpace(amazon.Options.MarketplaceId) ? AmazonListingMapper.FallbackMarketplaceId : amazon.Options.MarketplaceId.Trim();

    private async Task<AmazonSubmission> ChangeAsync(long userId, string? skuText, HttpMethod method, JsonObject? body,
        string kind, string value, string acceptedHeadline, CancellationToken ct)
    {
        var options = amazon.Options;
        var sku = (skuText ?? "").Trim();

        // The same refusal a submission gets: no production agreement, or no connection, and nothing is sent.
        if (AmazonSubmitGuard.Check(options) is { } problem)
        {
            var refused = Blank(AmazonSubmissionState.NotConfigured, sku);
            refused.Headline   = problem.Reason;
            refused.NextAction = problem.NextAction;
            return refused;
        }

        if (sku.Length == 0) return Blocked(sku, "Not sent. No SKU was given.");

        // Only what this app put on Amazon for this user. Any other SKU on the account is not this route's to touch.
        if (store.Find(userId, sku) is not { } row)
            return Blocked(sku, "Not sent. This SKU was not submitted to Amazon from this app, so it is not changed from here.");

        if (row.AmazonState == "not_found")
            return Blocked(sku, "Not sent. Amazon has no listing at this SKU.");

        if (row.PendingKind == "remove")
            return Blocked(sku, "Not sent. A removal of this listing was already submitted and Amazon has not finished it.");

        var path = AmazonListingsApi.ItemPath(options.SellerId, sku, options.MarketplaceId);
        var json = body is null ? "" : AmazonOfferPayload.ToJson(body);
        var call = new AmazonCall
        {
            Method      = method.Method,
            Url         = AmazonListingsApi.Redact(options.BaseUrl + path, options.SellerId),
            RequestBody = json,
        };

        try
        {
            using var content  = body is null ? null : new StringContent(json, Encoding.UTF8, "application/json");
            using var response = await amazon.SendAsync(method, path, content, ct);

            call.HttpStatus   = (int)response.StatusCode;
            call.ResponseBody = await response.Content.ReadAsStringAsync(ct);
            call.RequestId    = response.Headers.TryGetValues("x-amzn-RequestId", out var ids) ? ids.FirstOrDefault() ?? "" : "";

            var submission = AmazonSubmissionResponse.Parse(call.ResponseBody, call.HttpStatus.Value, sku);
            submission.Call          = call;
            submission.ProductType   = AmazonOfferPayload.GenericProductType;
            submission.Environment   = options.Environment.ToString();
            submission.MarketplaceId = options.MarketplaceId;

            if (submission.State == AmazonSubmissionState.Submitted)
            {
                store.NotePending(userId, sku, kind, value);
                submission.Headline   = acceptedHeadline;
                submission.NextAction = "Amazon has the request and has not shown the result yet. Refresh your listings in a few minutes.";
            }
            else
            {
                submission.Headline   = AmazonSubmissionWords.Describe(submission);
                submission.NextAction = submission.State == AmazonSubmissionState.Rejected
                    ? "Nothing changed on Amazon."
                    : "Refresh your listings to see what Amazon has before trying again.";
            }

            log.Add(submission.State == AmazonSubmissionState.Submitted ? "Info" : "Warning",
                $"Amazon listing {kind} change {submission.State}",
                $"SKU {sku}; {options.Environment}; HTTP {call.HttpStatus}; {submission.Errors.Count()} errors");
            return submission;
        }
        catch (AmazonTokenException ex)
        {
            var submission = Blank(AmazonSubmissionState.NotConfigured, sku);
            submission.Headline   = "Not sent. " + ex.Message;
            submission.NextAction = "Nothing was sent, so nothing on Amazon has changed.";
            return submission;
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException && !ct.IsCancellationRequested)
        {
            log.Add("Warning", $"Amazon listing {kind} change could not reach SP-API", ex.GetType().Name);

            var submission = Blank(AmazonSubmissionState.Error, sku);
            submission.Call       = call;
            submission.Headline   = "Amazon could not be reached, so whether this change arrived is unknown.";
            submission.NextAction = "Refresh your listings to see what Amazon has before trying again.";
            return submission;
        }
    }

    private AmazonSubmission Blocked(string? sku, string headline)
    {
        var submission = Blank(AmazonSubmissionState.Blocked, (sku ?? "").Trim());
        submission.Headline   = headline;
        submission.NextAction = "Nothing was sent, so nothing on Amazon has changed.";
        return submission;
    }

    private AmazonSubmission Blank(string state, string sku) => new()
    {
        State         = state,
        Sku           = sku,
        Environment   = amazon.Options.Environment.ToString(),
        MarketplaceId = amazon.Options.MarketplaceId,
    };
}

// ── Writing the record from the submit routes ─────────────────────────────────────────────────

/// <summary>
/// Called by the submit and listing-state routes. Never throws: a record that cannot be written
/// must not change what the seller is told about the submission itself.
/// </summary>
public static class AmazonListingRecorder
{
    public static long UserId(HttpContext context) => HostedAuth.CurrentUserId(context) ?? UserScope.DesktopOwner;

    /// <summary>
    /// Records a submission that was sent: one Amazon accepted, or one whose outcome is unknown
    /// because Amazon could not be reached after the request left. A refused or rejected one leaves
    /// nothing on Amazon and is not recorded.
    /// </summary>
    private static bool WasSent(AmazonSubmission submission) =>
        submission.State == AmazonSubmissionState.Submitted ||
        submission.State == AmazonSubmissionState.Error && submission.Call is not null;

    public static void Offer(HttpContext context, AmazonOfferRequest request, AmazonSubmission submission) =>
        Try(context, store =>
        {
            if (!WasSent(submission)) return;
            store.NoteSubmission(UserId(context), submission.Sku.Length > 0 ? submission.Sku : request.Sku,
                request.Asin, request.Title, request.Price,
                string.IsNullOrWhiteSpace(request.Currency) ? AmazonOfferPayload.DefaultCurrency : request.Currency,
                request.Quantity, request.Condition, "", "offer", submission.SubmissionId);
        });

    public static void Product(HttpContext context, AmazonProductSubmitRequest request, AmazonSubmission submission) =>
        Try(context, store =>
        {
            if (!WasSent(submission)) return;
            var draft = request.Draft ?? new();
            draft.SellerAttributes.TryGetValue("condition_type", out var condition);
            store.NoteSubmission(UserId(context), submission.Sku.Length > 0 ? submission.Sku : request.Sku,
                "", draft.Title, draft.Price > 0m ? draft.Price : null, AmazonOfferPayload.DefaultCurrency,
                request.Quantity, condition ?? "", submission.ProductType, "product", submission.SubmissionId);
        });

    /// <summary>A listing-state read. Carries no price or stock, so those are left as recorded.</summary>
    public static void State(HttpContext context, AmazonListingState state) =>
        Try(context, store =>
        {
            if (state.Status is not ("ok" or "not_found") || state.Sku.Length == 0) return;
            store.NoteState(UserId(context),
                new AmazonListingSnapshot(state.Sku, state.Status == "ok", state.Asin, state.ItemName, state.ProductType, "",
                    state.Statuses, null, "", null, state.Issues, ""),
                carriesOffer: false);
        });

    private static void Try(HttpContext context, Action<AmazonListingStore> write)
    {
        try
        {
            if (context.RequestServices.GetService<AmazonListingStore>() is { } store) write(store);
        }
        catch (Exception ex) when (ex is SqliteException or InvalidOperationException or IOException)
        {
            context.RequestServices.GetService<ActionLog>()?.Add("Warning", "Amazon listing record not written", ex.GetType().Name);
        }
    }
}

// ── Routes ────────────────────────────────────────────────────────────────────────────────────

/// <summary>
/// <c>GET /api/amazon/listings</c>, <c>PATCH /api/amazon/listings/price</c>,
/// <c>PATCH /api/amazon/listings/quantity</c>, <c>DELETE /api/amazon/listings?sku=</c> and
/// <c>POST /api/amazon/listings/forget</c>. All owner-only on the hosted build.
/// </summary>
public static class AmazonListingsEndpoints
{
    public const string ListPath     = "/api/amazon/listings";
    public const string PricePath    = "/api/amazon/listings/price";
    public const string QuantityPath = "/api/amazon/listings/quantity";
    public const string ForgetPath   = "/api/amazon/listings/forget";

    public static void Map(WebApplication app)
    {
        app.MapGet(ListPath, async (HttpContext context, AmazonListingsService service, CancellationToken ct) =>
            Results.Ok(Describe(await service.ListAsync(AmazonListingRecorder.UserId(context), ct))))
            .AmazonOwnerOnly();

        app.MapMethods(PricePath, ["PATCH"], async (AmazonListingChange change, HttpContext context,
                AmazonListingsService service, CancellationToken ct) =>
            Results.Ok(AmazonSubmitEndpoints.Describe(
                await service.ChangePriceAsync(AmazonListingRecorder.UserId(context), change, ct))))
            .AmazonOwnerOnly();

        app.MapMethods(QuantityPath, ["PATCH"], async (AmazonListingChange change, HttpContext context,
                AmazonListingsService service, CancellationToken ct) =>
            Results.Ok(AmazonSubmitEndpoints.Describe(
                await service.ChangeQuantityAsync(AmazonListingRecorder.UserId(context), change, ct))))
            .AmazonOwnerOnly();

        app.MapDelete(ListPath, async (string? sku, HttpContext context, AmazonListingsService service, CancellationToken ct) =>
            Results.Ok(AmazonSubmitEndpoints.Describe(
                await service.RemoveAsync(AmazonListingRecorder.UserId(context), sku, ct))))
            .AmazonOwnerOnly();

        app.MapPost(ForgetPath, (AmazonListingChange change, HttpContext context, AmazonListingsService service) =>
        {
            var (done, message) = service.Forget(AmazonListingRecorder.UserId(context), change.Sku);
            return Results.Ok(new { state = done ? "forgotten" : "blocked", headline = message, awaitingAmazon = false });
        }).AmazonOwnerOnly();
    }

    public static object Describe(AmazonListingsAnswer answer) => new
    {
        status    = answer.Status,
        message   = answer.Message,
        source    = answer.Source,
        checkedAt = answer.CheckedAt,
        count     = answer.Listings.Count,
        listings  = answer.Listings.Select(Describe),
    };

    public static object Describe(AmazonListedItem item)
    {
        var r = item.Record;
        var buyable = r.Statuses.Contains("BUYABLE", StringComparer.OrdinalIgnoreCase);
        var errors = r.Issues.Count(i => i.IsError);

        return new
        {
            sku          = r.Sku,
            asin         = r.Asin,
            title        = r.Title,
            price        = r.Price,
            currency     = r.Currency,
            quantity     = r.Quantity,
            condition    = r.Condition,
            productType  = r.ProductType,
            kind         = r.Kind,
            imageUrl     = r.ImageUrl,
            submittedAt  = r.SubmittedAt,
            // "" = Amazon has not been asked yet, "ok" = Amazon has the SKU, "not_found" = it does not.
            amazonState       = r.AmazonState,
            // Amazon's own words, unchanged.
            amazonStatuses    = r.Statuses,
            amazonSaysBuyable = buyable,
            statusLine        = StatusLine(r, buyable, errors),
            stateAt           = r.StateAt,
            fresh             = item.Fresh,
            pending = r.PendingKind.Length == 0 ? null : new
            {
                kind  = r.PendingKind,
                value = r.PendingValue,
                at    = r.PendingAt,
                line  = PendingLine(r),
            },
            canChange = r.AmazonState != "not_found" && r.PendingKind != "remove",
            url       = r.Asin.Length > 0 ? "https://www.amazon.com/dp/" + r.Asin : "",
            counts    = new { issues = r.Issues.Count, errors, warnings = r.Issues.Count(i => i.IsWarning) },
            issues    = r.Issues.Select(i => new
            {
                code = i.Code, severity = i.Severity, message = i.Message, attributeNames = i.AttributeNames,
            }),
        };
    }

    private static string StatusLine(AmazonListingRecord r, bool buyable, int errors) =>
        r.AmazonState == "not_found" ? "Amazon has no listing at this SKU." :
        r.AmazonState.Length == 0    ? "Submitted, awaiting Amazon. Amazon has not been asked about it yet." :
        errors > 0                   ? $"Amazon reports {errors} error{(errors == 1 ? "" : "s")} on this SKU." :
        r.Statuses.Count > 0         ? "Amazon reports " + string.Join(" and ", r.Statuses) + (buyable ? "." : ". Not buyable.") :
                                       "Submitted, awaiting Amazon. Amazon has the SKU and gives it no status yet.";

    private static string PendingLine(AmazonListingRecord r) => r.PendingKind switch
    {
        "price"    => $"Price change to {r.PendingValue} submitted, awaiting Amazon.",
        "quantity" => $"Quantity change to {r.PendingValue} submitted, awaiting Amazon.",
        "remove"   => "Removal submitted, awaiting Amazon.",
        _          => "",
    };
}
