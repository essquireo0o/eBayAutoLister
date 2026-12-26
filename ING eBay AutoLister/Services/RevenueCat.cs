using System.Collections.Concurrent;
using System.Globalization;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace ING_eBay_AutoLister.Services;

/// <summary>What the webhook did with one event. Every one of these is answered 200 except <see cref="Unauthorized"/>.</summary>
public enum WebhookOutcome
{
    /// <summary>The Authorization header was missing or wrong, or no secret is configured. 401.</summary>
    Unauthorized,
    /// <summary>The body was not a RevenueCat event. 200 — retrying a body that cannot be read helps nobody.</summary>
    Malformed,
    /// <summary>An event type this server does not act on.</summary>
    IgnoredType,
    /// <summary>The event is for an entitlement other than the one that means Pro here.</summary>
    IgnoredEntitlement,
    /// <summary>None of the ids on the event is an ING account.</summary>
    UnknownUser,
    /// <summary>Older than what the row already reflects.</summary>
    Stale,
    /// <summary>The row was written.</summary>
    Applied,
}

/// <summary>The outcome plus who it was for, for the log line and the tests.</summary>
public sealed record WebhookResult(WebhookOutcome Outcome, long? UserId = null, string? EventType = null);

/// <summary>
/// Snapraisal Pro, as sold by Apple and reported by RevenueCat: the webhook that hears about it,
/// the check every gate asks, and the endpoint the app reads.
/// </summary>
/// <remarks>
/// <para>
/// The trust chain is: the iPhone app signs into an ING account and gives RevenueCat that account's
/// numeric id as its appUserID; Apple takes the money; RevenueCat calls
/// <see cref="WebhookPath"/> here with a secret in the Authorization header. The server therefore
/// learns "account 42 is paid until the 9th" from RevenueCat and from nobody else. The app is never
/// asked whether it is Pro and nothing it sends can make it so.
/// </para>
/// <para>
/// The webhook is the primary source. RevenueCat's REST API is a backstop for the moment between a
/// purchase and its webhook, and for a webhook that never arrived — asked at most once every
/// <see cref="SubscriptionEntitlements.RecheckAfter"/> per account, on a short timeout, and a
/// failure there means "not Pro yet", never an error on the seller's request.
/// </para>
/// <para>
/// Hosted only. The desktop build has no accounts, so there is nobody to be Pro: nothing is
/// registered and nothing is mapped there.
/// </para>
/// </remarks>
public static class RevenueCat
{
    /// <summary>Where RevenueCat posts events. Anonymous to the cookie, closed by the header secret.</summary>
    public const string WebhookPath = "/api/revenuecat/webhook";

    /// <summary>Where a signed-in app asks what the server believes about its own account.</summary>
    public const string StatusPath = "/api/subscription/status";

    /// <summary>The exact Authorization header value RevenueCat is configured to send. Environment only.</summary>
    public const string WebhookAuthSetting = "REVENUECAT_WEBHOOK_AUTH";

    /// <summary>RevenueCat's V2 secret key, for the REST backstop. Environment only; optional.</summary>
    public const string SecretKeySetting = "REVENUECAT_SECRET_KEY";

    /// <summary>The RevenueCat project id. Optional — looked up from the key when unset.</summary>
    public const string ProjectIdSetting = "REVENUECAT_PROJECT_ID";

    /// <summary>The entitlement identifier(s) that mean Pro, comma-separated. Defaults to <see cref="DefaultEntitlement"/>.</summary>
    public const string EntitlementSetting = "REVENUECAT_ENTITLEMENT";

    /// <summary>What the app looks for in <c>info.entitlements.active</c> (SnapWorth subscriptionCatalog.ts).</summary>
    public const string DefaultEntitlement = "pro";

    /// <summary>A RevenueCat event is a few kilobytes. Anything past this is not one.</summary>
    public const int MaxBodyBytes = 256 * 1024;

    // What Pro raises the app's own meters to, and what Free gets. These mirror PRO_LIMITS and
    // FREE_LIMITS in the app's entitlements.ts and are reported, not invented here: the app draws
    // its meter from them, and the server-side caps that actually spend money are AiQuotaGate and
    // LiveCompsBudget.
    // Owner 2026-12-26: Pro gets 100 a day. The month figure is 31 full days, so only the day limit binds.
    public const int ProChecksPerDay    = 100;
    public const int ProChecksPerMonth  = 3100;
    public const int FreeChecksPerDay   = 3;
    public const int FreeChecksPerMonth = 30;

    /// <summary>The entitlement identifiers that count as Pro on this deployment.</summary>
    public static IReadOnlySet<string> EntitlementsFrom(IConfiguration configuration)
    {
        var raw = configuration[EntitlementSetting];
        var set = (raw ?? "")
            .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .ToHashSet(StringComparer.Ordinal);
        if (set.Count == 0) set.Add(DefaultEntitlement);
        return set;
    }

    // ── Registration ─────────────────────────────────────────────────────────────────────────

    /// <summary>
    /// Registers the subscription table, the REST backstop and the Pro check. Nothing at all in the
    /// desktop build.
    /// </summary>
    /// <param name="hosted">Overrides <see cref="HostedAuth.IsHostedBuild"/>. Tests pass both.</param>
    public static void AddSubscriptions(WebApplicationBuilder builder, bool? hosted = null)
    {
        if (!(hosted ?? HostedAuth.IsHostedBuild)) return;

        // TryAdd, so a test can point the table at a scratch database. Same pattern as UserStore.
        builder.Services.TryAddSingleton(sp => new SubscriptionStore(sp.GetRequiredService<ListingDatabase>()));
        builder.Services.TryAddSingleton(sp => new RevenueCatClient(sp.GetRequiredService<IConfiguration>()));
        builder.Services.TryAddSingleton(sp => new SubscriptionEntitlements(
            sp.GetRequiredService<SubscriptionStore>(),
            sp.GetRequiredService<RevenueCatClient>(),
            EntitlementsFrom(sp.GetRequiredService<IConfiguration>()),
            sp.GetService<ILogger<SubscriptionEntitlements>>()));
    }

    /// <summary>
    /// Maps the webhook and the status endpoint. Call after <see cref="HostedAuth.RequireSignIn"/>,
    /// with the other endpoints. Nothing is mapped in the desktop build.
    /// </summary>
    public static void MapSubscriptions(WebApplication app, bool? hosted = null)
    {
        if (!(hosted ?? HostedAuth.IsHostedBuild)) return;

        if (string.IsNullOrWhiteSpace(app.Configuration[WebhookAuthSetting]))
            app.Logger.LogWarning("RevenueCat: {Setting} is not set - every webhook call will be refused and no subscription can be recorded.", WebhookAuthSetting);

        // RevenueCat cannot sign in, so this is on the anonymous allow-list — and closed by the
        // Authorization header instead, checked before the body is even read. It is also the one
        // path Csrf lets through without a token (see Csrf.IsMachineCaller): a server calling a
        // server has no page to have read a cookie from.
        app.MapPost(WebhookPath, async (HttpContext context, IConfiguration config, SubscriptionStore store,
                                         UserStore users, SubscriptionEntitlements entitlements, ILoggerFactory logs) =>
        {
            var log = logs.CreateLogger("RevenueCat");

            if (!IsAuthorized(context.Request.Headers.Authorization.ToString(), config[WebhookAuthSetting]))
            {
                // No detail in the answer and none of the header in the log.
                log.LogWarning("RevenueCat webhook refused: bad or missing Authorization header.");
                return Results.Json(new { error = "unauthorized" }, statusCode: StatusCodes.Status401Unauthorized);
            }

            var body = await ReadBodyAsync(context.Request, MaxBodyBytes, context.RequestAborted);
            var result = body is null
                ? new WebhookResult(WebhookOutcome.Malformed)
                : Apply(body, store, id => users.Find(id) is not null, EntitlementsFrom(config));

            // A transfer names accounts but carries no dates: ask RevenueCat what each one has now,
            // off the request so the webhook still answers at once.
            if (result.Outcome == WebhookOutcome.IgnoredType && body is not null)
                foreach (var id in TransferAccounts(body, uid => users.Find(uid) is not null))
                    entitlements.RecheckInBackground(id, force: true);

            // Ids and event types only. Never the body: it carries the buyer's store identifiers.
            log.LogInformation("RevenueCat webhook: {Outcome} type={Type} user={User}",
                result.Outcome, result.EventType ?? "-", result.UserId?.ToString(CultureInfo.InvariantCulture) ?? "-");

            return Results.Ok(new { ok = true, outcome = result.Outcome.ToString() });
        }).AllowAnonymous();

        // Signed-in only, by the fallback policy. Answers for the caller's own account and takes no
        // id from the request, so nobody can read — or probe — anyone else's subscription.
        app.MapGet(StatusPath, async (HttpContext context, SubscriptionEntitlements entitlements) =>
        {
            if (HostedAuth.CurrentUserId(context) is not { } userId)
                return Results.Json(new { error = "Sign in first." }, statusCode: StatusCodes.Status401Unauthorized);

            // The one place that will wait (briefly) on RevenueCat: this is what the app calls
            // straight after a purchase, when the webhook may still be seconds away.
            var view = await entitlements.StatusAsync(userId, context.RequestAborted);
            return Results.Ok(view);
        });
    }

    // ── The header ───────────────────────────────────────────────────────────────────────────

    /// <summary>
    /// Whether the Authorization header is the configured secret. Constant-time, and false when no
    /// secret is configured — an unset variable must close the webhook, not open it.
    /// </summary>
    /// <remarks>
    /// RevenueCat sends the header value exactly as typed into its dashboard, so the comparison is
    /// against the whole header. <c>Bearer &lt;secret&gt;</c> is accepted as well, because that is
    /// the other thing a person reasonably types there.
    /// </remarks>
    public static bool IsAuthorized(string? header, string? secret)
    {
        if (string.IsNullOrWhiteSpace(secret) || string.IsNullOrEmpty(header)) return false;

        secret = secret.Trim();
        var sent = header.Trim();

        // Both comparisons always run, so which form matched is not visible in the timing.
        var bare   = FixedTimeEquals(sent, secret);
        var bearer = FixedTimeEquals(sent, "Bearer " + secret);
        return bare | bearer;
    }

    /// <summary>Compared as SHA-256 digests so neither length nor a matching prefix shows in the timing.</summary>
    private static bool FixedTimeEquals(string a, string b) =>
        CryptographicOperations.FixedTimeEquals(
            SHA256.HashData(Encoding.UTF8.GetBytes(a)),
            SHA256.HashData(Encoding.UTF8.GetBytes(b)));

    private static async Task<string?> ReadBodyAsync(HttpRequest request, int limit, CancellationToken ct)
    {
        if (request.ContentLength > limit) return null;

        var buffer = new byte[limit + 1];
        var read = 0;
        while (read < buffer.Length)
        {
            var n = await request.Body.ReadAsync(buffer.AsMemory(read, buffer.Length - read), ct);
            if (n == 0) break;
            read += n;
        }
        return read > limit ? null : Encoding.UTF8.GetString(buffer, 0, read);
    }

    // ── The event ────────────────────────────────────────────────────────────────────────────

    /// <summary>
    /// Applies one RevenueCat webhook body to the table. Pure apart from the store, so every event
    /// type can be tested without a server. The caller has already checked the header.
    /// </summary>
    /// <param name="isKnownUser">Whether an id is an ING account. An id that merely parses is not enough.</param>
    public static WebhookResult Apply(string body, SubscriptionStore store, Func<long, bool> isKnownUser,
                                      IReadOnlySet<string>? proEntitlements = null)
    {
        proEntitlements ??= new HashSet<string>(StringComparer.Ordinal) { DefaultEntitlement };

        JsonDocument doc;
        try { doc = JsonDocument.Parse(body); }
        catch (JsonException) { return new WebhookResult(WebhookOutcome.Malformed); }

        using (doc)
        {
            if (doc.RootElement.ValueKind != JsonValueKind.Object
                || !doc.RootElement.TryGetProperty("event", out var e) || e.ValueKind != JsonValueKind.Object)
                return new WebhookResult(WebhookOutcome.Malformed);

            var type = Text(e, "type")?.ToUpperInvariant();
            if (string.IsNullOrEmpty(type)) return new WebhookResult(WebhookOutcome.Malformed);

            var status = type switch
            {
                "INITIAL_PURCHASE" or "RENEWAL" or "PRODUCT_CHANGE" or "UNCANCELLATION"
                    or "SUBSCRIPTION_EXTENDED" => SubscriptionStatus.Active,
                "CANCELLATION"  => SubscriptionStatus.Cancelled,
                "BILLING_ISSUE" => SubscriptionStatus.BillingIssue,
                "EXPIRATION"    => SubscriptionStatus.Expired,
                _               => null,
            };
            if (status is null) return new WebhookResult(WebhookOutcome.IgnoredType, EventType: type);

            // Which entitlement. An event that names entitlements must name the Pro one. An event
            // that names none can only END something already recorded — it can never grant.
            var named   = Entitlements(e);
            var matched = named.FirstOrDefault(proEntitlements.Contains);
            var grants  = status == SubscriptionStatus.Active;
            if (matched is null && (named.Count > 0 || grants))
                return new WebhookResult(WebhookOutcome.IgnoredEntitlement, EventType: type);

            var userId = KnownUser(e, isKnownUser);
            if (userId is null) return new WebhookResult(WebhookOutcome.UnknownUser, EventType: type);

            // Nothing recorded and nothing named: an ending for a subscription this server never
            // counted as Pro. Writing a row for it would only be noise.
            if (matched is null && store.Find(userId.Value) is null)
                return new WebhookResult(WebhookOutcome.IgnoredEntitlement, userId, type);

            var periodEnd = Millis(e, "expiration_at_ms");

            // A billing issue keeps Pro through Apple's grace period when there is one.
            if (status == SubscriptionStatus.BillingIssue
                && Millis(e, "grace_period_expiration_at_ms") is { } grace
                && (periodEnd is null || grace > periodEnd))
                periodEnd = grace;

            var written = store.Upsert(userId.Value, status, Text(e, "product_id"), matched,
                                       periodEnd, type, Millis(e, "event_timestamp_ms"), Text(e, "environment"));

            return new WebhookResult(written ? WebhookOutcome.Applied : WebhookOutcome.Stale, userId, type);
        }
    }

    /// <summary>
    /// The ING account an event is about: the first of <c>app_user_id</c>,
    /// <c>original_app_user_id</c> and <c>aliases</c> that is a real account. One account, not all
    /// of them — one purchase must never make two accounts Pro.
    /// </summary>
    private static long? KnownUser(JsonElement e, Func<long, bool> isKnownUser)
    {
        foreach (var candidate in CandidateIds(e))
            if (isKnownUser(candidate)) return candidate;
        return null;
    }

    private static IEnumerable<long> CandidateIds(JsonElement e)
    {
        var seen = new HashSet<long>();
        foreach (var raw in new[] { Text(e, "app_user_id"), Text(e, "original_app_user_id") }.Concat(Strings(e, "aliases")))
            if (AccountId(raw) is { } id && seen.Add(id)) yield return id;
    }

    /// <summary>
    /// An ING account id out of a RevenueCat app user id, or null. Digits only: RevenueCat's
    /// anonymous ids (<c>$RCAnonymousID:…</c>) and anything signed, spaced or decimal are not accounts.
    /// </summary>
    public static long? AccountId(string? appUserId)
    {
        if (string.IsNullOrEmpty(appUserId) || appUserId.Length > 18) return null;
        foreach (var ch in appUserId) if (ch is < '0' or > '9') return null;
        return long.TryParse(appUserId, NumberStyles.None, CultureInfo.InvariantCulture, out var id) && id > 0 ? id : null;
    }

    /// <summary>The known accounts named by a TRANSFER event, on either side of it.</summary>
    private static List<long> TransferAccounts(string body, Func<long, bool> isKnownUser)
    {
        var found = new List<long>();
        try
        {
            using var doc = JsonDocument.Parse(body);
            if (doc.RootElement.ValueKind != JsonValueKind.Object
                || !doc.RootElement.TryGetProperty("event", out var e) || e.ValueKind != JsonValueKind.Object
                || !string.Equals(Text(e, "type"), "TRANSFER", StringComparison.OrdinalIgnoreCase))
                return found;

            foreach (var raw in Strings(e, "transferred_from").Concat(Strings(e, "transferred_to")))
                if (AccountId(raw) is { } id && isKnownUser(id) && !found.Contains(id)) found.Add(id);
        }
        catch (JsonException) { }
        return found;
    }

    private static List<string> Entitlements(JsonElement e)
    {
        var list = Strings(e, "entitlement_ids").ToList();
        if (list.Count == 0 && Text(e, "entitlement_id") is { Length: > 0 } single) list.Add(single);
        return list;
    }

    private static string? Text(JsonElement e, string name) =>
        e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    private static IEnumerable<string> Strings(JsonElement e, string name)
    {
        if (!e.TryGetProperty(name, out var v) || v.ValueKind != JsonValueKind.Array) yield break;
        foreach (var item in v.EnumerateArray())
            if (item.ValueKind == JsonValueKind.String && item.GetString() is { Length: > 0 } s) yield return s;
    }

    private static DateTimeOffset? Millis(JsonElement e, string name)
    {
        if (!e.TryGetProperty(name, out var v) || v.ValueKind != JsonValueKind.Number || !v.TryGetInt64(out var ms)) return null;
        // Outside what a DateTimeOffset can hold is not a date RevenueCat sent.
        if (ms <= 0 || ms > 253_402_300_799_999) return null;
        return DateTimeOffset.FromUnixTimeMilliseconds(ms);
    }
}

/// <summary>What RevenueCat's REST API says an account has right now.</summary>
/// <param name="Active">True when the Pro entitlement is active.</param>
/// <param name="ExpiresAt">When it ends. Null with <paramref name="Active"/> false.</param>
public sealed record RevenueCatEntitlement(bool Active, DateTimeOffset? ExpiresAt, string Entitlement);

/// <summary>
/// The server's own read of RevenueCat (REST API v2), used only as a backstop to the webhook.
/// </summary>
/// <remarks>
/// Every method returns null rather than throwing when RevenueCat cannot be reached, is slow, or
/// answers something unexpected. Null means "could not tell", and the caller treats that as "not
/// Pro for now" — a backstop that could fail a seller's request would be worse than none.
/// </remarks>
public class RevenueCatClient
{
    /// <summary>How long one call may take. This sits near a request path; it must not hold one up.</summary>
    public static readonly TimeSpan Timeout = TimeSpan.FromSeconds(4);

    private const string Api = "https://api.revenuecat.com/v2";

    private readonly string? _secretKey;
    private readonly HttpClient _http;
    private string? _projectId;
    private Dictionary<string, string>? _entitlementKeysById;

    public RevenueCatClient(IConfiguration configuration, HttpMessageHandler? handler = null)
    {
        _secretKey = configuration[RevenueCat.SecretKeySetting]?.Trim();
        _projectId = configuration[RevenueCat.ProjectIdSetting]?.Trim();
        if (string.IsNullOrEmpty(_projectId)) _projectId = null;
        _http = handler is null ? new HttpClient() : new HttpClient(handler);
        _http.Timeout = Timeout;
    }

    /// <summary>False when no secret key is set: the backstop is off and the webhook stands alone.</summary>
    public virtual bool Configured => !string.IsNullOrEmpty(_secretKey);

    /// <summary>
    /// The account's Pro entitlement as RevenueCat has it now: active with an end date, not active,
    /// or null when that could not be established.
    /// </summary>
    public virtual async Task<RevenueCatEntitlement?> ProEntitlementAsync(long userId, IReadOnlySet<string> proEntitlements,
                                                                          CancellationToken ct = default)
    {
        if (!Configured) return null;

        try
        {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(Timeout);

            var project = _projectId ??= await ProjectIdAsync(cts.Token);
            if (project is null) return null;

            var keys = _entitlementKeysById ??= await EntitlementKeysAsync(project, cts.Token);
            if (keys is null) return null;

            var customer = userId.ToString(CultureInfo.InvariantCulture);
            using var response = await SendAsync($"/projects/{project}/customers/{customer}/active_entitlements", cts.Token);

            // RevenueCat has never seen this account: a definite "not Pro", not a failure.
            if (response.StatusCode == System.Net.HttpStatusCode.NotFound)
                return new RevenueCatEntitlement(false, null, "");
            if (!response.IsSuccessStatusCode) return null;

            using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync(cts.Token));
            if (!doc.RootElement.TryGetProperty("items", out var items) || items.ValueKind != JsonValueKind.Array)
                return null;

            RevenueCatEntitlement? best = null;
            foreach (var item in items.EnumerateArray())
            {
                if (!item.TryGetProperty("entitlement_id", out var idElement) || idElement.GetString() is not { } id) continue;
                if (!keys.TryGetValue(id, out var lookupKey) || !proEntitlements.Contains(lookupKey)) continue;

                // expires_at is epoch milliseconds, or null for something that never lapses.
                var expires = item.TryGetProperty("expires_at", out var x) && x.ValueKind == JsonValueKind.Number && x.TryGetInt64(out var ms)
                    ? DateTimeOffset.FromUnixTimeMilliseconds(ms)
                    : DateTimeOffset.UtcNow.AddYears(1);

                if (best is null || expires > best.ExpiresAt) best = new RevenueCatEntitlement(true, expires, lookupKey);
            }

            return best ?? new RevenueCatEntitlement(false, null, "");
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or OperationCanceledException
                                       or JsonException or InvalidOperationException or KeyNotFoundException)
        {
            return null;
        }
    }

    /// <summary>The project the key belongs to. A V2 secret key is scoped to one.</summary>
    private async Task<string?> ProjectIdAsync(CancellationToken ct)
    {
        using var response = await SendAsync("/projects", ct);
        if (!response.IsSuccessStatusCode) return null;

        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync(ct));
        foreach (var item in doc.RootElement.GetProperty("items").EnumerateArray())
            if (item.TryGetProperty("id", out var id) && id.GetString() is { Length: > 0 } value
                && value.All(ch => char.IsAsciiLetterOrDigit(ch) || ch is '_' or '-'))
                return value;
        return null;
    }

    /// <summary>
    /// RevenueCat's internal entitlement ids mapped to their identifiers. The customer endpoint
    /// answers with the internal id; "pro" is the identifier.
    /// </summary>
    private async Task<Dictionary<string, string>?> EntitlementKeysAsync(string project, CancellationToken ct)
    {
        using var response = await SendAsync($"/projects/{project}/entitlements?limit=100", ct);
        if (!response.IsSuccessStatusCode) return null;

        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync(ct));
        var map = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var item in doc.RootElement.GetProperty("items").EnumerateArray())
            if (item.TryGetProperty("id", out var id) && id.GetString() is { } key
                && item.TryGetProperty("lookup_key", out var lookup) && lookup.GetString() is { } value)
                map[key] = value;
        return map;
    }

    private async Task<HttpResponseMessage> SendAsync(string path, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, Api + path);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _secretKey);
        return await _http.SendAsync(request, ct);
    }
}

/// <summary>What <see cref="RevenueCat.StatusPath"/> answers. Property names are the app's contract.</summary>
public sealed record SubscriptionView(
    bool Pro, string Status, DateTimeOffset? ExpiresAt, string ProductId, bool WillRenew,
    SubscriptionLimits Limits, SubscriptionFeatures Features);

/// <summary>The app's own value-check meter for this plan (entitlements.ts PRO_LIMITS / FREE_LIMITS).</summary>
public sealed record SubscriptionLimits(int ChecksPerDay, int ChecksPerMonth);

/// <summary>The Pro-only things the app unlocks on the phone, decided here rather than there.</summary>
public sealed record SubscriptionFeatures(bool FullHistory, bool CsvExport, bool NoWatermark);

/// <summary>
/// The one question every gate asks — is this account Pro — answered from
/// <see cref="SubscriptionStore"/>, with RevenueCat's REST API as an out-of-band backstop.
/// </summary>
public sealed class SubscriptionEntitlements
{
    /// <summary>The soonest RevenueCat is asked about the same account again.</summary>
    public static readonly TimeSpan RecheckAfter = TimeSpan.FromMinutes(10);

    private readonly SubscriptionStore _store;
    private readonly RevenueCatClient? _client;
    private readonly IReadOnlySet<string> _proEntitlements;
    private readonly ILogger? _log;
    private readonly ConcurrentDictionary<long, DateTimeOffset> _lastAsked = new();
    private readonly ConcurrentDictionary<long, Task> _inFlight = new();

    public SubscriptionEntitlements(SubscriptionStore store, RevenueCatClient? client = null,
                                    IReadOnlySet<string>? proEntitlements = null, ILogger? log = null)
    {
        _store  = store;
        _client = client;
        _proEntitlements = proEntitlements ?? new HashSet<string>(StringComparer.Ordinal) { RevenueCat.DefaultEntitlement };
        _log    = log;
    }

    /// <summary>
    /// Whether the account is Pro, from the local table. Never waits on the network: when the table
    /// cannot say (no row, or a period that ran out with no word of renewal or expiry) it answers
    /// "not Pro" now and asks RevenueCat in the background so the next call knows.
    /// </summary>
    public bool IsPro(long userId)
    {
        var row = _store.Find(userId);
        if (SubscriptionStore.IsPro(row, _store.Now)) return true;

        if (NeedsBackstop(row)) RecheckInBackground(userId);
        return false;
    }

    /// <summary>The signed-in account on this request, or false when there is none.</summary>
    public bool IsPro(HttpContext context) =>
        HostedAuth.CurrentUserId(context) is { } userId && IsPro(userId);

    /// <summary>
    /// What to tell the app. Waits for the backstop when the table cannot say — bounded by
    /// <see cref="RevenueCatClient.Timeout"/> — because this is the call made right after a purchase.
    /// </summary>
    public async Task<SubscriptionView> StatusAsync(long userId, CancellationToken ct = default)
    {
        var row = _store.Find(userId);
        if (!SubscriptionStore.IsPro(row, _store.Now) && NeedsBackstop(row))
        {
            try { await RecheckAsync(userId, force: false).WaitAsync(RevenueCatClient.Timeout, ct); }
            catch (Exception ex) when (ex is TimeoutException or OperationCanceledException) { /* answer from the table */ }
            row = _store.Find(userId);
        }

        var now = _store.Now;
        var pro = SubscriptionStore.IsPro(row, now);

        // A row whose date has passed reads as expired whatever its last event said.
        var status = row is null ? "none"
                   : pro ? row.Status
                   : SubscriptionStatus.Expired;

        return new SubscriptionView(
            Pro:       pro,
            Status:    status,
            ExpiresAt: row?.CurrentPeriodEnd,
            ProductId: row?.ProductId ?? "",
            WillRenew: pro && row!.Status == SubscriptionStatus.Active,
            Limits:    pro ? new SubscriptionLimits(RevenueCat.ProChecksPerDay, RevenueCat.ProChecksPerMonth)
                           : new SubscriptionLimits(RevenueCat.FreeChecksPerDay, RevenueCat.FreeChecksPerMonth),
            Features:  new SubscriptionFeatures(FullHistory: pro, CsvExport: pro, NoWatermark: pro));
    }

    /// <summary>Asks RevenueCat about an account without making anybody wait for the answer.</summary>
    public void RecheckInBackground(long userId, bool force = false) => _ = RecheckAsync(userId, force);

    /// <summary>
    /// True when the table is not a full answer: nothing recorded, or a period that ended while the
    /// last word was still "paid" — which is what a missed RENEWAL or EXPIRATION webhook looks like.
    /// </summary>
    private bool NeedsBackstop(SubscriptionRecord? row) =>
        _client is { Configured: true }
        && (row is null || (row.Status != SubscriptionStatus.Expired
                            && (row.CurrentPeriodEnd is null || row.CurrentPeriodEnd <= _store.Now)));

    private Task RecheckAsync(long userId, bool force)
    {
        if (_client is not { Configured: true }) return Task.CompletedTask;

        var now = _store.Now;
        if (!force && _lastAsked.TryGetValue(userId, out var asked) && now - asked < RecheckAfter)
            return _inFlight.TryGetValue(userId, out var running) ? running : Task.CompletedTask;
        _lastAsked[userId] = now;

        return _inFlight.GetOrAdd(userId, id => Task.Run(async () =>
        {
            try
            {
                var answer = await _client.ProEntitlementAsync(id, _proEntitlements);
                if (answer is null) return;   // could not tell: leave the table alone

                // Stamped with the row's existing event time (or the epoch), never "now": this is
                // a reading, not an event, and it must not outrank a webhook that is still on its way.
                var row = _store.Find(id);
                var at  = row?.EventAt ?? DateTimeOffset.UnixEpoch;

                if (answer.Active)
                    _store.Upsert(id, SubscriptionStatus.Active, null, answer.Entitlement, answer.ExpiresAt,
                                  "REST_BACKSTOP", at);
                else if (row is not null && row.Status != SubscriptionStatus.Expired)
                    _store.Upsert(id, SubscriptionStatus.Expired, null, null, null, "REST_BACKSTOP", at);
            }
            catch (Exception ex)
            {
                _log?.LogWarning("RevenueCat backstop check for user {User} failed: {Message}", id, ex.Message);
            }
            finally
            {
                _inFlight.TryRemove(id, out _);
            }
        }));
    }
}
