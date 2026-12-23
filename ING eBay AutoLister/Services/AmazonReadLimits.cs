using ING_eBay_AutoLister.Models;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;

namespace ING_eBay_AutoLister.Services;

// ── How often one user may make this engine ask Amazon ────────────────────────────────────────
//
// Amazon's limits are per application or per seller account, not per user of this engine: the
// catalogue search allows about two requests a second for the whole account, the fee estimate one.
// One user asking in a loop would therefore use up the allowance of everybody else. So each read
// route that asks Amazon has a small per-user allowance, kept in memory:
//
//   a burst of 5, refilled at 1 a second, counted per user and per route.
//
// The phone app's own pace is well inside that: the fee estimate is asked 700 ms after typing
// stops, and the new-product walk asks the form about three times in a row. A request over the
// allowance is answered with the route's own "could not ask" status and one plain sentence, and
// Amazon is not asked.
//
// Catalogue search results are also kept for a few minutes and shared between users. That data is
// Amazon's public catalogue. Nothing private to a seller account (restrictions, fees) is ever kept.

/// <summary>A per-user, per-route token bucket. In memory only; a restart empties it.</summary>
public sealed class AmazonReadThrottle
{
    /// <summary>How many requests one user may make to one route at once.</summary>
    public const int Burst = 5;

    /// <summary>How long it takes to earn one request back.</summary>
    public static readonly TimeSpan Refill = TimeSpan.FromSeconds(1);

    /// <summary>What a caller over the allowance is told. Amazon is not asked.</summary>
    public const string Sentence = "Too many requests to Amazon. Wait a moment and try again.";

    /// <summary>Buckets idle this long are dropped the next time the table is tidied.</summary>
    private static readonly TimeSpan Idle = TimeSpan.FromMinutes(10);

    private const int TidyAbove = 2000;

    private readonly Dictionary<(long User, string Route), Bucket> _buckets = [];
    private readonly object _gate = new();

    /// <summary>The time. Replaced in tests.</summary>
    public Func<DateTimeOffset> Clock { get; set; } = () => DateTimeOffset.UtcNow;

    private sealed class Bucket
    {
        public double Tokens;
        public DateTimeOffset At;
    }

    /// <summary>Takes one request from this user's allowance for this route. False when there is none left.</summary>
    public bool TryTake(long userId, string route)
    {
        var now = Clock();

        lock (_gate)
        {
            if (_buckets.Count > TidyAbove)
                foreach (var key in _buckets.Where(b => now - b.Value.At > Idle).Select(b => b.Key).ToList())
                    _buckets.Remove(key);

            if (!_buckets.TryGetValue((userId, route), out var bucket))
                _buckets[(userId, route)] = bucket = new Bucket { Tokens = Burst, At = now };

            var earned = (now - bucket.At).TotalSeconds / Refill.TotalSeconds;
            if (earned > 0)
            {
                bucket.Tokens = Math.Min(Burst, bucket.Tokens + earned);
                bucket.At = now;
            }

            if (bucket.Tokens < 1) return false;

            bucket.Tokens -= 1;
            return true;
        }
    }
}

/// <summary>
/// Catalogue search answers, kept for a few minutes and shared by every user. Public catalogue data only.
/// </summary>
public sealed class AmazonCatalogCache
{
    /// <summary>How long an answer is reused.</summary>
    public static readonly TimeSpan Lifetime = TimeSpan.FromMinutes(5);

    /// <summary>The most answers kept. The oldest goes first.</summary>
    public const int MaxEntries = 200;

    private readonly Dictionary<string, (AmazonCatalogAnswer Answer, DateTimeOffset At)> _entries = new(StringComparer.Ordinal);
    private readonly object _gate = new();

    /// <summary>The time. Replaced in tests.</summary>
    public Func<DateTimeOffset> Clock { get; set; } = () => DateTimeOffset.UtcNow;

    /// <summary>
    /// One key for every way of typing the same search: the marketplace, the barcode's digits, and
    /// the words in lower case as they would be sent to Amazon.
    /// </summary>
    public static string Key(string marketplaceId, string? query, string? upc)
    {
        var barcode = AmazonCatalogParser.Barcode(upc)?.Digits ?? (upc ?? "").Trim();
        return $"{marketplaceId.Trim()}|{barcode}|{AmazonCatalogParser.Keywords(query).ToLowerInvariant()}";
    }

    public AmazonCatalogAnswer? Get(string key)
    {
        var now = Clock();
        lock (_gate)
        {
            if (!_entries.TryGetValue(key, out var entry)) return null;
            if (now - entry.At < Lifetime) return entry.Answer;

            _entries.Remove(key);
            return null;
        }
    }

    public void Put(string key, AmazonCatalogAnswer answer)
    {
        var now = Clock();
        lock (_gate)
        {
            if (_entries.Count >= MaxEntries && !_entries.ContainsKey(key))
            {
                foreach (var old in _entries.Where(e => now - e.Value.At >= Lifetime).Select(e => e.Key).ToList())
                    _entries.Remove(old);
                if (_entries.Count >= MaxEntries)
                    _entries.Remove(_entries.MinBy(e => e.Value.At).Key);
            }

            _entries[key] = (answer, now);
        }
    }
}

/// <summary>Which route an allowance is counted for, and what that route answers when it is used up.</summary>
public sealed record AmazonReadLimit(string Route, Func<EndpointFilterInvocationContext, object> Refused);

public static class AmazonReadLimits
{
    public const string CatalogRoute = "catalog";

    /// <summary>Registers the allowance and the catalogue cache. One of each for the process.</summary>
    public static void AddServices(IServiceCollection services)
    {
        services.AddSingleton<AmazonReadThrottle>();
        services.AddSingleton<AmazonCatalogCache>();
    }

    // Each answer below is the route's own shape with its own "could not ask" status, so the phone
    // app reads it the way it reads an Amazon 429.

    public static readonly AmazonReadLimit Restrictions = new("restrictions", context =>
        AmazonSellabilityEndpoints.Describe(new AmazonRestrictionsAnswer(
            AmazonSellabilityStatus.Unavailable, null, AmazonReadThrottle.Sentence,
            AmazonSellabilityService.Asin(Query(context, "asin")) ?? "", Query(context, "condition"), [])));

    public static readonly AmazonReadLimit Fees = new("fees", context =>
        AmazonSellabilityEndpoints.Describe(new AmazonFeesAnswer(
            AmazonSellabilityStatus.Unavailable, AmazonReadThrottle.Sentence,
            AmazonSellabilityService.Asin(Query(context, "asin")) ?? "", AmazonFeesParser.Price(Query(context, "price")),
            AmazonOfferPayload.DefaultCurrency, null, null, null, null, [], "")));

    public static readonly AmazonReadLimit ProductForm = new("product-form", _ =>
        AmazonProductForm.Describe(new AmazonListingFill
        {
            Status   = AmazonDefinitionStatus.Error,
            Message  = AmazonReadThrottle.Sentence,
            Headline = AmazonReadThrottle.Sentence,
        }));

    public static readonly AmazonReadLimit ProductFormTypes = new("product-form-types", context =>
    {
        var query   = Query(context, "query");
        var byTitle = query.Length == 0 && Query(context, "title").Length > 0;
        var words   = byTitle ? Query(context, "title") : query;
        if (words.Length > 200) words = words[..200];

        return AmazonProductForm.Describe(new AmazonProductTypeSearchResult
        {
            Query = words, Status = AmazonDefinitionStatus.Error, Message = AmazonReadThrottle.Sentence,
        }, byTitle, "");
    });

    private static string Query(EndpointFilterInvocationContext context, string name) =>
        context.HttpContext.Request.Query[name].ToString().Trim();

    /// <summary>
    /// Counts each request to this route against the caller's allowance, after any owner gate.
    /// </summary>
    /// <remarks>
    /// Does nothing where no <see cref="AmazonReadThrottle"/> is registered, and nothing while this
    /// request has no Amazon connection it could ask with: the route then says so itself.
    /// </remarks>
    public static RouteHandlerBuilder AmazonReadLimited(this RouteHandlerBuilder builder, AmazonReadLimit limit) =>
        builder.AddEndpointFilter(async (context, next) =>
            Allowed(context.HttpContext, limit.Route) ? await next(context) : Results.Ok(limit.Refused(context)));

    private static bool Allowed(HttpContext context, string route)
    {
        if (context.RequestServices.GetService<AmazonReadThrottle>() is not { } throttle) return true;
        if (context.RequestServices.GetService<AmazonOptions>() is { CanObtainToken: false }) return true;

        return throttle.TryTake(AmazonListingRecorder.UserId(context), route);
    }

    /// <summary>
    /// The catalogue search with the shared cache in front of it and the caller's allowance behind that.
    /// </summary>
    /// <remarks>
    /// An answer already held costs nothing and asks Amazon nothing. Only what Amazon itself
    /// answered is kept: products, or "none". A failure is never kept.
    /// </remarks>
    public static async Task<AmazonCatalogAnswer> CatalogAsync(
        HttpContext context, AmazonCatalogService catalog, string? query, string? upc, CancellationToken ct)
    {
        if (!catalog.Ready) return await catalog.SearchAsync(query, upc, ct);

        var cache = context.RequestServices.GetService<AmazonCatalogCache>();
        var key   = AmazonCatalogCache.Key(catalog.MarketplaceId, query, upc);
        if (cache?.Get(key) is { } held) return held;

        if (!Allowed(context, CatalogRoute))
            return new(AmazonCatalogStatus.Unavailable, AmazonReadThrottle.Sentence, []);

        var answer = await catalog.SearchAsync(query, upc, ct);
        if (answer.Status is AmazonCatalogStatus.Ok or AmazonCatalogStatus.None)
            cache?.Put(key, answer);
        return answer;
    }
}
