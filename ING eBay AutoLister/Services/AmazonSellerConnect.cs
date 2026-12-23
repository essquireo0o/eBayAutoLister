using System.Globalization;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.Data.Sqlite;

namespace ING_eBay_AutoLister.Services;

// ── Every subscriber's own Amazon seller account ──────────────────────────────────────────────
//
// Until this file the hosted deployment held ONE Amazon seller grant: the owner's, from the server's
// environment, and the owner gate (AmazonAccess) kept everybody else away from it. This is the path
// for a subscriber to connect their OWN seller account, following Amazon's "website authorization
// workflow" (developer-docs.amazon/sp-api/docs/website-authorization-workflow):
//
//   1. the app asks POST /api/amazon/connect/start, signed in. The answer carries the Seller
//      Central consent URL, with a signed, expiring state that names the user who asked;
//   2. the seller's browser goes through GET /api/amazon/connect/go, which leaves that state in a
//      short-lived cookie in THAT browser and sends it on to Seller Central;
//   3. after consent Amazon loads the application's log-in URI (GET /api/amazon/connect/login) with
//      amazon_callback_uri and amazon_state; the cookie says which sign-in this is, and the browser
//      is sent back to Amazon with amazon_state, state and redirect_uri;
//   4. Amazon then loads the redirect URI (GET /api/amazon/connect/return) with state,
//      selling_partner_id and spapi_oauth_code. The state is verified (signature, expiry, not used
//      before, and equal to the cookie), the code is exchanged at Login with Amazon, and the refresh
//      token and seller id are stored encrypted in the row of the user the state names.
//
// THE HARD FACT, recorded and not worked around: Amazon only lets OTHER sellers authorise an
// application that is registered as a PUBLIC application (a private one cannot use OAuth at all),
// and the owner's current application is private. So all of this sits behind Amazon:SellerConnect,
// which is off unless a deployment sets it to the literal "true". With it off every route here
// answers "not available", no table is created, and nothing about the owner's connection changes.

/// <summary>What a deployment has to say before any seller can connect their own Amazon account.</summary>
/// <param name="Enabled">Off unless <see cref="EnabledSetting"/> is the literal <c>true</c>.</param>
/// <param name="ApplicationId">The SP-API application id (<c>amzn1.sp.solution…</c>), which is not the LWA client id.</param>
/// <param name="RedirectUri">The redirect URI registered with the application, or empty for this site's own.</param>
/// <param name="Draft">Adds <c>version=beta</c>, which is how Amazon lets a Draft application be authorised for testing.</param>
/// <param name="SellerCentralUrl">Overrides the Seller Central address looked up from the marketplace.</param>
public sealed record AmazonSellerConnectOptions(
    bool Enabled, string ApplicationId, string RedirectUri, bool Draft, string SellerCentralUrl)
{
    /// <summary>As an environment variable: <c>Amazon__SellerConnect</c>.</summary>
    public const string EnabledSetting = "Amazon:SellerConnect";

    /// <summary>As an environment variable: <c>Amazon__ApplicationId</c>.</summary>
    public const string ApplicationIdSetting = "Amazon:ApplicationId";

    /// <summary>As an environment variable: <c>Amazon__ConnectRedirectUri</c>.</summary>
    public const string RedirectUriSetting = "Amazon:ConnectRedirectUri";

    /// <summary>As an environment variable: <c>Amazon__ConnectDraft</c>.</summary>
    public const string DraftSetting = "Amazon:ConnectDraft";

    /// <summary>As an environment variable: <c>Amazon__SellerCentralUrl</c>.</summary>
    public const string SellerCentralSetting = "Amazon:SellerCentralUrl";

    public static AmazonSellerConnectOptions Off { get; } = new(false, "", "", false, "");

    public static AmazonSellerConnectOptions FromConfiguration(IConfiguration configuration) => new(
        Enabled:          IsTrue(configuration[EnabledSetting]),
        ApplicationId:    (configuration[ApplicationIdSetting] ?? "").Trim(),
        RedirectUri:      (configuration[RedirectUriSetting] ?? "").Trim(),
        Draft:            IsTrue(configuration[DraftSetting]),
        SellerCentralUrl: (configuration[SellerCentralSetting] ?? "").Trim().TrimEnd('/'));

    // Only the literal word. A typo leaves the feature off, which is the harmless half of the mistake.
    private static bool IsTrue(string? value) => bool.TryParse((value ?? "").Trim(), out var on) && on;
}

/// <summary>Where a seller signs in to authorise an application, by marketplace.</summary>
/// <remarks>
/// From Amazon's "Seller Central URLs" page. Only the stores this deployment's region covers are
/// listed; anything else has to be named with <see cref="AmazonSellerConnectOptions.SellerCentralSetting"/>
/// rather than guessed.
/// </remarks>
public static class AmazonSellerCentral
{
    public const string ConsentPath = "/apps/authorize/consent";

    /// <summary>The https Seller Central address for this marketplace, or null when it is not known.</summary>
    public static string? BaseUrl(string? marketplaceId, string? configured = null)
    {
        var set = (configured ?? "").Trim().TrimEnd('/');
        if (set.Length > 0)
            return Uri.TryCreate(set, UriKind.Absolute, out var uri) && uri.Scheme == Uri.UriSchemeHttps ? set : null;

        return (marketplaceId ?? "").Trim() switch
        {
            "ATVPDKIKX0DER"  => "https://sellercentral.amazon.com",     // United States
            "A2EUQ1WTGCTBG2" => "https://sellercentral.amazon.ca",      // Canada
            "A1AM78C64UM0Y8" => "https://sellercentral.amazon.com.mx",  // Mexico
            "A2Q3Y263D00KWC" => "https://sellercentral.amazon.com.br",  // Brazil
            _                => null,
        };
    }

    /// <summary>The consent URL: Seller Central, the application, the state, and nothing else.</summary>
    public static string ConsentUrl(string sellerCentral, string applicationId, string state, bool draft) =>
        $"{sellerCentral.TrimEnd('/')}{ConsentPath}?application_id={Uri.EscapeDataString(applicationId)}" +
        $"&state={Uri.EscapeDataString(state)}{(draft ? "&version=beta" : "")}";

    /// <summary>
    /// True when <paramref name="callback"/> is an https address on Amazon's own site for this store.
    /// </summary>
    /// <remarks>
    /// The log-in step redirects the browser to an address taken from the query string, carrying the
    /// state. Sent anywhere but Amazon that is an open redirect with a live sign-in on it, so the
    /// host has to be the Seller Central host or the Amazon site it belongs to.
    /// </remarks>
    public static bool IsAmazonCallback(string? callback, string sellerCentral)
    {
        if (!Uri.TryCreate((callback ?? "").Trim(), UriKind.Absolute, out var uri)) return false;
        if (uri.Scheme != Uri.UriSchemeHttps || uri.UserInfo.Length > 0) return false;
        if (!Uri.TryCreate(sellerCentral, UriKind.Absolute, out var central)) return false;

        var centralHost = central.Host.ToLowerInvariant();
        var site = centralHost.StartsWith("sellercentral.", StringComparison.Ordinal)
            ? centralHost["sellercentral.".Length..] : centralHost;
        var host = uri.Host.ToLowerInvariant();

        return host == centralHost || host == site || host.EndsWith("." + site, StringComparison.Ordinal);
    }
}

// ── The grant, and where it is kept ───────────────────────────────────────────────────────────

/// <summary>One seller's authorisation of this application, as stored.</summary>
/// <param name="RefreshToken">Login with Amazon's refresh token. The whole connection.</param>
/// <param name="SellerId">Amazon's <c>selling_partner_id</c> for the seller who authorised.</param>
/// <param name="ConnectedAt">When it was stored, UTC, ISO 8601.</param>
/// <param name="ConsentAt">When THIS user agreed that submissions may create real listings, or empty.</param>
/// <param name="BrokenAt">When Amazon answered <c>invalid_grant</c> for it, or empty.</param>
public sealed record AmazonSellerGrant(
    string RefreshToken, string SellerId, string ConnectedAt, string ConsentAt = "", string BrokenAt = "");

/// <summary>What is stored for one user: a grant, nothing, or a row that will not decrypt.</summary>
public sealed record StoredSellerGrant(AmazonSellerGrant? Grant, bool Unreadable);

/// <summary>
/// Each user's own Amazon grant: one encrypted row per user in the app database.
/// </summary>
/// <remarks>
/// <para>
/// The same shape and the same cipher as <see cref="UserCredentialsStore"/> — a row keyed on the
/// user id, holding one blob encrypted with <see cref="CredentialCipher"/>, so the refresh token and
/// the seller id are never on disk in the clear. A table of its own rather than two more fields in
/// the <c>user_credentials</c> blob, for two reasons: that blob is rewritten whole by every settings
/// save, and the general save route (<c>/api/setup/save</c>) must never be a way to write an Amazon
/// grant; and rows written before the owner gate existed may still hold Amazon values somebody
/// typed, which must not start counting as a grant.
/// </para>
/// <para>
/// The table has a <c>user_id</c> column, so deleting an account removes the row (see
/// <see cref="AccountDeletion"/>). It is created the first time it is needed; with the feature
/// switched off the only thing that can need it is a disconnect request.
/// </para>
/// </remarks>
public sealed class AmazonSellerGrantStore
{
    private readonly string _databasePath;
    private readonly CredentialCipher _cipher;
    private readonly object _gate = new();
    private bool _ready;

    public AmazonSellerGrantStore(ListingDatabase database, CredentialCipher cipher)
        : this(database.DatabasePath, cipher) { }

    public AmazonSellerGrantStore(string databasePath, CredentialCipher cipher)
    {
        _databasePath = databasePath;
        _cipher       = cipher;
    }

    public StoredSellerGrant Load(long userId)
    {
        var stored = ReadStoredText(userId);
        if (stored is null) return new StoredSellerGrant(null, Unreadable: false);
        if (!_cipher.TryUnprotect(stored, out var json)) return new StoredSellerGrant(null, Unreadable: true);

        try
        {
            var grant = JsonSerializer.Deserialize<AmazonSellerGrant>(json);
            if (grant is not null && !string.IsNullOrWhiteSpace(grant.RefreshToken) && !string.IsNullOrWhiteSpace(grant.SellerId))
                return new StoredSellerGrant(grant, Unreadable: false);
        }
        catch (JsonException) { /* decrypted, but not a grant */ }

        return new StoredSellerGrant(null, Unreadable: true);
    }

    /// <summary>Replaces this user's grant. Encrypted before it reaches the database.</summary>
    public void Save(long userId, AmazonSellerGrant grant)
    {
        ArgumentNullException.ThrowIfNull(grant);
        var payload = _cipher.Protect(JsonSerializer.Serialize(grant));

        lock (_gate)
        {
            using var connection = Open();
            using var upsert = connection.CreateCommand();
            upsert.CommandText = """
                INSERT INTO amazon_seller_grants (user_id, grant_data, updated_at)
                VALUES (@user, @data, @at)
                ON CONFLICT(user_id) DO UPDATE SET grant_data = excluded.grant_data, updated_at = excluded.updated_at;
                """;
            upsert.Parameters.AddWithValue("@user", userId);
            upsert.Parameters.AddWithValue("@data", payload);
            upsert.Parameters.AddWithValue("@at", DateTimeOffset.UtcNow.ToString("O", CultureInfo.InvariantCulture));
            upsert.ExecuteNonQuery();
        }
    }

    /// <summary>Changes this user's own grant in place. Does nothing when there is none to change.</summary>
    public bool Update(long userId, Func<AmazonSellerGrant, AmazonSellerGrant> change)
    {
        lock (_gate)
        {
            if (Load(userId).Grant is not { } grant) return false;
            Save(userId, change(grant));
            return true;
        }
    }

    /// <summary>Removes this user's grant. True when there was a row.</summary>
    public bool Delete(long userId)
    {
        lock (_gate)
        {
            using var connection = Open();
            using var delete = connection.CreateCommand();
            delete.CommandText = "DELETE FROM amazon_seller_grants WHERE user_id = @user;";
            delete.Parameters.AddWithValue("@user", userId);
            return delete.ExecuteNonQuery() > 0;
        }
    }

    /// <summary>Exactly the text held for this user, ciphertext and all. For a test to read.</summary>
    public string? ReadStoredText(long userId)
    {
        lock (_gate)
        {
            using var connection = Open();
            using var select = connection.CreateCommand();
            select.CommandText = "SELECT grant_data FROM amazon_seller_grants WHERE user_id = @user LIMIT 1;";
            select.Parameters.AddWithValue("@user", userId);
            return select.ExecuteScalar() as string;
        }
    }

    private SqliteConnection Open()
    {
        var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = _databasePath }.ToString());
        connection.Open();

        if (!_ready)
        {
            using var create = connection.CreateCommand();
            create.CommandText = """
                CREATE TABLE IF NOT EXISTS amazon_seller_grants (
                    user_id    INTEGER PRIMARY KEY,
                    grant_data TEXT NOT NULL,
                    updated_at TEXT NOT NULL
                );
                """;
            create.ExecuteNonQuery();
            _ready = true;
        }

        return connection;
    }
}

// ── The state ─────────────────────────────────────────────────────────────────────────────────

public enum AmazonStateCheck { Valid, Missing, Malformed, BadSignature, Expired, Used }

/// <summary>
/// The <c>state</c> sent to Amazon: who started this sign-in and until when, signed.
/// </summary>
/// <remarks>
/// <para>
/// <c>base64url("1.{userId}.{expiryUnixSeconds}.{nonce}") + "." + base64url(HMAC-SHA256)</c>. The
/// key is derived from the deployment's credential encryption key, so a state made anywhere else
/// does not verify, and changing one character of the user id breaks the signature. It names the
/// user by row id only: no email and nothing else personal travels to Amazon.
/// </para>
/// <para>
/// One use. A state that has stored a grant is remembered until it would have expired anyway, so the
/// link Amazon returned cannot be replayed.
/// </para>
/// </remarks>
public sealed class AmazonConnectState
{
    /// <summary>Amazon's documentation says a sign-in that takes longer than ten minutes may fail on its side.</summary>
    public static readonly TimeSpan Lifetime = TimeSpan.FromMinutes(15);

    private readonly byte[] _key;
    private readonly Func<DateTimeOffset> _now;
    private readonly Dictionary<string, long> _used = [];
    private readonly object _gate = new();

    public AmazonConnectState(byte[] key, Func<DateTimeOffset>? now = null)
    {
        ArgumentNullException.ThrowIfNull(key);
        if (key.Length < 16) throw new ArgumentException("The state signing key is too short.", nameof(key));
        _key = key;
        _now = now ?? (() => DateTimeOffset.UtcNow);
    }

    /// <summary>A signer keyed from the same secret the credential rows are encrypted with.</summary>
    public static AmazonConnectState FromConfiguration(IConfiguration configuration, Func<DateTimeOffset>? now = null)
    {
        var material = configuration[CredentialCipher.KeySetting] ?? configuration[CredentialCipher.KeyEnvironmentVariable];
        if (string.IsNullOrWhiteSpace(material))
            throw new InvalidOperationException(
                $"Connecting an Amazon seller account needs {CredentialCipher.KeySetting} to be set: the sign-in state is signed with a key derived from it.");

        return new AmazonConnectState(
            HMACSHA256.HashData(Encoding.UTF8.GetBytes(material.Trim()),
                                Encoding.UTF8.GetBytes("ING Amazon seller connect state v1")),
            now);
    }

    public string Issue(long userId)
    {
        var expires = _now().Add(Lifetime).ToUnixTimeSeconds();
        var nonce   = Convert.ToHexString(RandomNumberGenerator.GetBytes(16)).ToLowerInvariant();
        var payload = Encoding.UTF8.GetBytes(
            string.Create(CultureInfo.InvariantCulture, $"1.{userId}.{expires}.{nonce}"));

        return Encode(payload) + "." + Encode(HMACSHA256.HashData(_key, payload));
    }

    /// <summary>Whether this state is one of ours, in date and unused, and whose it is.</summary>
    public AmazonStateCheck Verify(string? state, out long userId)
    {
        userId = 0;
        if (string.IsNullOrWhiteSpace(state)) return AmazonStateCheck.Missing;

        var parts = state.Trim().Split('.');
        if (parts.Length != 2 || !TryDecode(parts[0], out var payload) || !TryDecode(parts[1], out var signature))
            return AmazonStateCheck.Malformed;

        if (!CryptographicOperations.FixedTimeEquals(HMACSHA256.HashData(_key, payload), signature))
            return AmazonStateCheck.BadSignature;

        var fields = Encoding.UTF8.GetString(payload).Split('.');
        if (fields.Length != 4 || fields[0] != "1" ||
            !long.TryParse(fields[1], NumberStyles.None, CultureInfo.InvariantCulture, out var user) || user <= 0 ||
            !long.TryParse(fields[2], NumberStyles.None, CultureInfo.InvariantCulture, out var expires))
            return AmazonStateCheck.Malformed;

        var now = _now().ToUnixTimeSeconds();
        if (now >= expires) return AmazonStateCheck.Expired;

        lock (_gate)
        {
            if (_used.ContainsKey(fields[3])) return AmazonStateCheck.Used;
        }

        userId = user;
        return AmazonStateCheck.Valid;
    }

    /// <summary>Spends a state. False when it was not valid, or somebody spent it first.</summary>
    public bool Consume(string? state)
    {
        if (Verify(state, out _) != AmazonStateCheck.Valid) return false;

        var fields = Encoding.UTF8.GetString(Decode(state!.Trim().Split('.')[0])).Split('.');
        var now    = _now().ToUnixTimeSeconds();

        lock (_gate)
        {
            foreach (var spent in _used.Where(entry => entry.Value <= now).Select(entry => entry.Key).ToList())
                _used.Remove(spent);

            return _used.TryAdd(fields[3], long.Parse(fields[2], CultureInfo.InvariantCulture));
        }
    }

    /// <summary>True when the two states are the same one. Constant time.</summary>
    public static bool Same(string? left, string? right)
    {
        if (string.IsNullOrEmpty(left) || string.IsNullOrEmpty(right)) return false;
        return CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(left.Trim()), Encoding.UTF8.GetBytes(right.Trim()));
    }

    private static string Encode(byte[] bytes) =>
        Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    private static byte[] Decode(string text)
    {
        var padded = text.Replace('-', '+').Replace('_', '/');
        return Convert.FromBase64String(padded + new string('=', (4 - padded.Length % 4) % 4));
    }

    private static bool TryDecode(string text, out byte[] bytes)
    {
        bytes = [];
        if (text.Length is 0 or > 400 || !Regex.IsMatch(text, "^[A-Za-z0-9_-]+$")) return false;
        try { bytes = Decode(text); return true; }
        catch (FormatException) { return false; }
    }
}

// ── Whose grant a request runs on ─────────────────────────────────────────────────────────────

/// <summary>
/// Resolves the <see cref="AmazonOptions"/> for whoever is asking. The one place that decides it.
/// </summary>
/// <remarks>
/// <list type="bullet">
/// <item>A user who connected their own seller account gets the deployment's application with THEIR
/// refresh token, THEIR seller id and THEIR production agreement
/// (<see cref="AmazonGrantKind.Seller"/>).</item>
/// <item>The configured owner, with no grant of their own, gets the server-wide connection exactly as
/// before (<see cref="AmazonGrantKind.Server"/>).</item>
/// <item>Everybody else gets the server-wide connection marked <see cref="AmazonGrantKind.ServerShared"/>:
/// good for the public reads every user already had (catalogue search, asking prices), refused for
/// anything that is not a GET, and carrying no production agreement. The gate
/// (<see cref="AmazonAccess"/>) keeps them off the private routes; this is the second lock.</item>
/// </list>
/// <para>
/// Options are built from the user id of the request in flight and from nothing a request can send,
/// so there is no parameter by which user A could ask for user B's grant.
/// </para>
/// </remarks>
public sealed class AmazonSellerAccounts
{
    private const string RequestCacheKey = "ing.amazon.options";

    private readonly AmazonOptions _server;
    private readonly AmazonOptions _shared;
    private readonly AmazonAccessOptions _access;
    private readonly Lazy<AmazonSellerGrantStore> _store;
    private readonly IHttpContextAccessor? _http;

    public AmazonSellerAccounts(
        AmazonOptions server, AmazonAccessOptions access, AmazonSellerConnectOptions connect,
        Func<AmazonSellerGrantStore> store, IHttpContextAccessor? http = null)
    {
        _server = server;
        _shared = server.AsSharedReadOnly();
        _access = access;
        Connect = connect;
        _store  = new Lazy<AmazonSellerGrantStore>(store);
        _http   = http;
    }

    public AmazonSellerConnectOptions Connect { get; }

    /// <summary>True when sellers may connect their own accounts on this deployment.</summary>
    public bool Enabled => _access.Hosted && Connect.Enabled;

    /// <summary>The deployment's own application and connection, as configured. Never a user's.</summary>
    public AmazonOptions Server => _server;

    /// <summary>The store. Only touched while <see cref="Enabled"/>, so an idle feature creates no table.</summary>
    public AmazonSellerGrantStore Store => _store.Value;

    /// <summary>This user's own grant, or null. Always null while the feature is off.</summary>
    public AmazonSellerGrant? OwnGrant(long? userId) =>
        Enabled && userId is { } id ? Store.Load(id).Grant : null;

    /// <summary>The options a request made by <paramref name="userId"/> runs on.</summary>
    public AmazonOptions OptionsFor(long? userId)
    {
        if (OwnGrant(userId) is { } grant)
        {
            var id = userId!.Value;
            return _server.ForSeller(id, grant.RefreshToken, grant.SellerId,
                consent: () => Enabled ? Store.Load(id).Grant?.ConsentAt ?? "" : "",
                invalidGrant: () => MarkBroken(id));
        }

        return userId is { } user && user == _access.OwnerId ? _server : _shared;
    }

    /// <summary>The options for the request in flight. Outside a request: the server's own.</summary>
    public AmazonOptions Current
    {
        get
        {
            if (_http?.HttpContext is not { } context) return _server;

            if (context.Items.TryGetValue(RequestCacheKey, out var cached) && cached is AmazonOptions known)
                return known;

            var options = OptionsFor(HostedAuth.CurrentUserId(context));
            context.Items[RequestCacheKey] = options;
            return options;
        }
    }

    /// <summary>Records or withdraws this user's own production agreement. False when they have no grant.</summary>
    public bool RecordConsent(long userId, bool agree)
    {
        if (!Enabled) return false;
        var changed = Store.Update(userId, grant => grant with
        {
            ConsentAt = agree ? DateTime.UtcNow.ToString("u", CultureInfo.InvariantCulture) : "",
        });
        Forget();
        return changed;
    }

    /// <summary>Stores a new grant for this user, replacing any earlier one and its agreement.</summary>
    public void Save(long userId, string refreshToken, string sellerId)
    {
        Store.Save(userId, new AmazonSellerGrant(refreshToken, sellerId,
            DateTimeOffset.UtcNow.ToString("O", CultureInfo.InvariantCulture)));
        Forget();
    }

    /// <summary>Removes this user's grant. Allowed with the feature off, so nobody is left unable to leave.</summary>
    public bool Disconnect(long userId)
    {
        if (!_access.Hosted) return false;
        var removed = Store.Delete(userId);
        Forget();
        return removed;
    }

    private void MarkBroken(long userId)
    {
        if (!Enabled) return;
        Store.Update(userId, grant => grant.BrokenAt.Length > 0 ? grant : grant with
        {
            BrokenAt = DateTimeOffset.UtcNow.ToString("O", CultureInfo.InvariantCulture),
        });
    }

    private void Forget() => _http?.HttpContext?.Items.Remove(RequestCacheKey);
}

// ── Trading the code for a refresh token ──────────────────────────────────────────────────────

/// <param name="ErrorCode">Login with Amazon's own <c>error</c> word, or this app's. Never a body.</param>
public sealed record AmazonCodeExchangeResult(bool Succeeded, string RefreshToken, string ErrorCode, int? HttpStatus);

/// <summary>
/// The one request that turns <c>spapi_oauth_code</c> into a refresh token.
/// </summary>
/// <remarks>
/// <c>POST https://api.amazon.com/auth/o2/token</c>, form encoded: <c>grant_type=authorization_code</c>,
/// <c>code</c>, <c>redirect_uri</c>, <c>client_id</c>, <c>client_secret</c>. The code lasts five
/// minutes and works once, so this is asked once and never retried. Neither the code nor the
/// response body is logged or returned.
/// </remarks>
public sealed class AmazonCodeExchange(IHttpClientFactory httpClientFactory)
{
    public async Task<AmazonCodeExchangeResult> ExchangeAsync(
        AmazonOptions application, string code, string redirectUri, CancellationToken cancellationToken = default)
    {
        var client = httpClientFactory.CreateClient();
        client.Timeout = TimeSpan.FromSeconds(30);
        client.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));

        var body = new FormUrlEncodedContent([
            new KeyValuePair<string, string>("grant_type", "authorization_code"),
            new KeyValuePair<string, string>("code", code),
            new KeyValuePair<string, string>("redirect_uri", redirectUri),
            new KeyValuePair<string, string>("client_id", application.ClientId),
            new KeyValuePair<string, string>("client_secret", application.ClientSecret),
        ]);

        int status;
        string text;
        try
        {
            using var response = await client.PostAsync(AmazonEndpoints.LwaTokenUrl, body, cancellationToken);
            status = (int)response.StatusCode;
            text   = await response.Content.ReadAsStringAsync(cancellationToken);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
        {
            return new(false, "", "unreachable", null);
        }

        if (status is < 200 or >= 300)
            return new(false, "", AmazonLwaClassifier.ErrorCode(text) ?? "refused", status);

        try
        {
            using var doc = JsonDocument.Parse(text);
            if (doc.RootElement.ValueKind == JsonValueKind.Object &&
                doc.RootElement.TryGetProperty("refresh_token", out var token) &&
                token.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(token.GetString()))
                return new(true, token.GetString()!, "", status);
        }
        catch (JsonException) { /* falls through */ }

        return new(false, "", "no_refresh_token", status);
    }
}

// ── The routes ────────────────────────────────────────────────────────────────────────────────

public static class AmazonSellerConnectEndpoints
{
    public const string StartPath      = "/api/amazon/connect/start";
    public const string GoPath         = "/api/amazon/connect/go";
    public const string LoginPath      = "/api/amazon/connect/login";
    public const string ReturnPath     = "/api/amazon/connect/return";
    public const string StatusPath     = "/api/amazon/connect/status";
    public const string DisconnectPath = "/api/amazon/connect/disconnect";

    /// <summary>Holds the state in the browser that started the sign-in, and nowhere else.</summary>
    public const string CookieName = "ing_amz_connect";

    private const string CookiePath = "/api/amazon/connect";

    /// <summary>Amazon asks sellers to authorise a public application again every 365 days.</summary>
    public const int RenewAfterDays = 365;

    /// <summary>What a seller needs on Amazon's side, said once and in the same words everywhere.</summary>
    public const string Requirements =
        "You need an Amazon seller account on the Professional selling plan, and you sign in to Seller Central as its main user.";

    public const string RevokeAdvice =
        "To withdraw the permission at Amazon as well, open Seller Central, Apps and Services, Manage Your Apps, and disable this app.";

    /// <summary>Registers what the routes need. Hosted only; the desktop build has no accounts.</summary>
    public static void AddServices(IServiceCollection services, IConfiguration configuration)
    {
        services.AddSingleton(sp => AmazonConnectState.FromConfiguration(configuration));
        services.AddSingleton<AmazonCodeExchange>();
    }

    public static void Map(WebApplication app)
    {
        ArgumentNullException.ThrowIfNull(app);

        // ── Asked by the app, signed in ───────────────────────────────────────────────────────

        app.MapGet(StatusPath, (HttpContext context) => Results.Ok(Status(context)));

        app.MapPost(StartPath, (HttpContext context, IConfiguration configuration, ActionLog log) =>
        {
            if (Accounts(context) is not { Enabled: true } accounts) return Results.Ok(StartProblem(NotAvailable));
            if (HostedAuth.CurrentUserId(context) is not { } user)
                return Results.Ok(StartProblem(("not_signed_in", "Sign in, then try again.")));
            if (Setup(accounts, context) is not { } setup)
                return Results.Ok(StartProblem(("not_configured",
                    "Connecting an Amazon seller account is switched on but not fully set up on this server.")));

            var states = context.RequestServices.GetRequiredService<AmazonConnectState>();
            var state  = states.Issue(user);

            log.Add("Info", "Amazon seller sign-in started", "The consent page opens in the browser.");

            return Results.Ok(new
            {
                status       = "ok",
                message      = "",
                // What the app opens: this site first, so the browser that goes to Amazon is the one
                // that comes back, then straight on to consentUrl.
                url          = $"{setup.Origin}{GoPath}?state={Uri.EscapeDataString(state)}",
                consentUrl   = AmazonSellerCentral.ConsentUrl(setup.SellerCentral, accounts.Connect.ApplicationId, state, accounts.Connect.Draft),
                expiresAt    = DateTimeOffset.UtcNow.Add(AmazonConnectState.Lifetime).ToString("O", CultureInfo.InvariantCulture),
                requirements = Requirements,
            });
        });

        app.MapPost(DisconnectPath, (HttpContext context, ActionLog log) =>
        {
            if (Accounts(context) is not { } accounts || HostedAuth.CurrentUserId(context) is not { } user)
                return Results.Ok(new { status = "not_connected", message = "There is no Amazon seller account connected here.", connection = Status(context) });

            var removed = accounts.Disconnect(user);
            if (removed) log.Add("Info", "Amazon seller account disconnected", "The stored authorisation was removed.");

            return Results.Ok(new
            {
                status     = removed ? "disconnected" : "not_connected",
                message    = removed
                    ? "Your Amazon seller account is disconnected from Snapraisal. " + RevokeAdvice
                    : "There is no Amazon seller account connected here.",
                connection = Status(context),
            });
        });

        // ── Loaded by the seller's browser, which has no session with this site ──────────────
        // Each of the three is closed by the signed state instead: nothing here trusts a request
        // for who it is, only for holding a state this server signed for one user.

        app.MapGet(GoPath, (string? state, HttpContext context) =>
        {
            if (Accounts(context) is not { Enabled: true } accounts || Setup(accounts, context) is not { } setup)
                return Page(context, StatusCodes.Status404NotFound, "Not available",
                    "Connecting an Amazon seller account is not available here.");

            var states = context.RequestServices.GetRequiredService<AmazonConnectState>();
            if (states.Verify(state, out _) != AmazonStateCheck.Valid)
                return Page(context, StatusCodes.Status400BadRequest, "This link has expired",
                    "Go back to Snapraisal and tap Connect Amazon again.");

            context.Response.Cookies.Append(CookieName, state!.Trim(), new CookieOptions
            {
                HttpOnly = true,
                Secure   = context.Request.IsHttps,
                SameSite = SameSiteMode.Lax,   // sent on the top-level navigation back from Amazon
                Path     = CookiePath,
                MaxAge   = AmazonConnectState.Lifetime,
                IsEssential = true,
            });
            Harden(context);
            return Results.Redirect(AmazonSellerCentral.ConsentUrl(
                setup.SellerCentral, accounts.Connect.ApplicationId, state.Trim(), accounts.Connect.Draft));
        }).AllowAnonymous();

        app.MapGet(LoginPath, (string? amazon_callback_uri, string? amazon_state, HttpContext context) =>
        {
            if (Accounts(context) is not { Enabled: true } accounts || Setup(accounts, context) is not { } setup)
                return Page(context, StatusCodes.Status404NotFound, "Not available",
                    "Connecting an Amazon seller account is not available here.");

            var states = context.RequestServices.GetRequiredService<AmazonConnectState>();
            var state  = context.Request.Cookies[CookieName];

            // No sign-in in flight in this browser: the seller started on Amazon's side, or the
            // fifteen minutes ran out. Nothing is sent back to Amazon.
            if (states.Verify(state, out _) != AmazonStateCheck.Valid)
                return Page(context, StatusCodes.Status400BadRequest, "Start in Snapraisal",
                    "Open Snapraisal, go to Settings and tap Connect Amazon. That opens Amazon's page for you.");

            if (string.IsNullOrWhiteSpace(amazon_state) || amazon_state.Length > 2000 ||
                !AmazonSellerCentral.IsAmazonCallback(amazon_callback_uri, setup.SellerCentral))
                return Page(context, StatusCodes.Status400BadRequest, "Amazon's link could not be used",
                    "Nothing was connected. Go back to Snapraisal and tap Connect Amazon again.");

            var callback  = amazon_callback_uri!.Trim();
            var separator = callback.Contains('?') ? '&' : '?';
            Harden(context);
            return Results.Redirect(
                $"{callback}{separator}amazon_state={Uri.EscapeDataString(amazon_state)}" +
                $"&state={Uri.EscapeDataString(state!.Trim())}" +
                $"&redirect_uri={Uri.EscapeDataString(setup.RedirectUri)}" +
                (accounts.Connect.Draft ? "&version=beta" : ""));
        }).AllowAnonymous();

        app.MapGet(ReturnPath, async (string? state, string? selling_partner_id, string? spapi_oauth_code,
            HttpContext context, CancellationToken cancellationToken) =>
        {
            if (Accounts(context) is not { Enabled: true } accounts || Setup(accounts, context) is not { } setup)
                return Page(context, StatusCodes.Status404NotFound, "Not available",
                    "Connecting an Amazon seller account is not available here.");

            var states = context.RequestServices.GetRequiredService<AmazonConnectState>();
            var check  = states.Verify(state, out var user);

            // "Reject the authorization if the state doesn't match." The state has to be one this
            // server signed, in date, unused, AND the one this same browser set out with.
            if (check != AmazonStateCheck.Valid || !AmazonConnectState.Same(state, context.Request.Cookies[CookieName]))
                return Page(context, StatusCodes.Status400BadRequest, "Nothing was connected",
                    check is AmazonStateCheck.Expired or AmazonStateCheck.Used
                        ? "This sign-in has expired or was already used. Go back to Snapraisal and tap Connect Amazon again."
                        : "This sign-in was not started from this browser. Go back to Snapraisal and tap Connect Amazon again.");

            var seller = (selling_partner_id ?? "").Trim();
            var code   = (spapi_oauth_code ?? "").Trim();
            if (!Regex.IsMatch(seller, "^[A-Za-z0-9]{5,40}$") || code.Length is 0 or > 1024)
                return Page(context, StatusCodes.Status400BadRequest, "Nothing was connected",
                    "Amazon came back without an authorisation. Go back to Snapraisal and tap Connect Amazon again.");

            // Spent before the exchange, so a second load of this address can never run it twice.
            if (!states.Consume(state))
                return Page(context, StatusCodes.Status400BadRequest, "Nothing was connected",
                    "This sign-in was already used. Go back to Snapraisal and tap Connect Amazon again.");

            context.Response.Cookies.Delete(CookieName, new CookieOptions { Path = CookiePath });

            var exchange = await context.RequestServices.GetRequiredService<AmazonCodeExchange>()
                .ExchangeAsync(accounts.Server, code, setup.RedirectUri, cancellationToken);

            if (!exchange.Succeeded)
                return Page(context, StatusCodes.Status502BadGateway, "Nothing was connected",
                    $"Amazon did not issue an authorisation ({exchange.ErrorCode}). Go back to Snapraisal and tap Connect Amazon again.");

            accounts.Save(user, exchange.RefreshToken, seller);

            return Page(context, StatusCodes.Status200OK, "Amazon seller account connected",
                "You can close this page and go back to Snapraisal.");
        }).AllowAnonymous();
    }

    // ── What the app is told ──────────────────────────────────────────────────────────────────

    /// <summary>The caller's own connection. Says nothing about anybody else's.</summary>
    public static object Status(HttpContext context)
    {
        var accounts  = Accounts(context);
        var user      = HostedAuth.CurrentUserId(context);
        var available = accounts is { Enabled: true };
        var stored    = available && user is { } id ? accounts!.Store.Load(id) : new StoredSellerGrant(null, false);
        var isOwner   = user is { } u && AmazonAccess.Options(context.RequestServices).OwnerId == u;

        object Answer(string state, string headline, string nextAction, AmazonSellerGrant? grant = null) => new
        {
            available,
            state,
            connected      = grant is not null,
            grant          = grant is not null ? "own" : isOwner ? "server" : "none",
            sellerId       = grant?.SellerId ?? "",
            connectedAt    = grant?.ConnectedAt ?? "",
            renewBy        = grant is null ? "" : RenewBy(grant.ConnectedAt),
            needsReconnect = grant is { BrokenAt.Length: > 0 } || stored.Unreadable,
            headline,
            nextAction,
            requirements   = Requirements,
        };

        if (stored.Grant is { } own)
            return own.BrokenAt.Length > 0
                ? Answer("needs_reconnect", "Amazon no longer accepts this connection.", "Tap Connect Amazon to sign in again.", own)
                : Answer("connected", "Your Amazon seller account is connected.", "", own);

        if (stored.Unreadable)
            return Answer("needs_reconnect", "The stored Amazon connection could not be read.", "Tap Connect Amazon to sign in again.");

        if (isOwner)
            return Answer("server_account", "This account uses the Amazon connection set up on the server.", "");

        return available
            ? Answer("not_connected", "No Amazon seller account is connected.", "Tap Connect Amazon to sign in to Seller Central.")
            : Answer("not_available", "Connecting your own Amazon seller account is not available yet.", "");
    }

    private static string RenewBy(string connectedAt) =>
        DateTimeOffset.TryParse(connectedAt, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var at)
            ? at.AddDays(RenewAfterDays).ToString("O", CultureInfo.InvariantCulture) : "";

    private static readonly (string Status, string Message) NotAvailable =
        ("not_available", "Connecting your own Amazon seller account is not available yet.");

    private static object StartProblem((string Status, string Message) problem) => new
    {
        status = problem.Status, message = problem.Message, url = "", consentUrl = "", expiresAt = "", requirements = Requirements,
    };

    // ── Shared pieces ─────────────────────────────────────────────────────────────────────────

    private static AmazonSellerAccounts? Accounts(HttpContext context) =>
        context.RequestServices.GetService<AmazonSellerAccounts>();

    private sealed record ConnectSetup(string SellerCentral, string RedirectUri, string Origin);

    /// <summary>
    /// Everything a sign-in needs, or null. A sign-in that cannot come back is not started.
    /// </summary>
    private static ConnectSetup? Setup(AmazonSellerAccounts accounts, HttpContext context)
    {
        var connect = accounts.Connect;
        var server  = accounts.Server;

        if (connect.ApplicationId.Length == 0 || !server.HasApplication) return null;
        if (AmazonSellerCentral.BaseUrl(server.MarketplaceId, connect.SellerCentralUrl) is not { } sellerCentral) return null;

        string? redirect = null;
        if (connect.RedirectUri.Length > 0)
        {
            if (Uri.TryCreate(connect.RedirectUri, UriKind.Absolute, out var set) && set.Scheme == Uri.UriSchemeHttps)
                redirect = connect.RedirectUri;
        }
        else if (context.Request.IsHttps && context.Request.Host.HasValue)
        {
            redirect = $"https://{context.Request.Host}{ReturnPath}";
        }
        if (redirect is null) return null;

        var origin = context.Request.Host.HasValue
            ? $"{context.Request.Scheme}://{context.Request.Host}"
            : new Uri(redirect).GetLeftPart(UriPartial.Authority);

        return new ConnectSetup(sellerCentral, redirect, origin);
    }

    /// <summary>Amazon's guidance for these pages: no referrer, so the state does not leak in one.</summary>
    private static void Harden(HttpContext context)
    {
        context.Response.Headers["Referrer-Policy"] = "no-referrer";
        context.Response.Headers.CacheControl = "no-store";
    }

    private static IResult Page(HttpContext context, int status, string title, string message)
    {
        Harden(context);
        var t = System.Net.WebUtility.HtmlEncode(title);
        var m = System.Net.WebUtility.HtmlEncode(message);
        return Results.Content(
            "<!DOCTYPE html><html lang=\"en\"><head><meta charset=\"utf-8\">" +
            "<meta name=\"viewport\" content=\"width=device-width, initial-scale=1\">" +
            "<meta name=\"referrer\" content=\"no-referrer\">" +
            $"<title>{t}</title></head>" +
            "<body style=\"font:17px system-ui;padding:40px 24px;max-width:560px;margin:auto;color:#12262b\">" +
            $"<h1 style=\"font-size:22px\">{t}</h1><p>{m}</p></body></html>",
            "text/html; charset=utf-8", statusCode: status);
    }
}
