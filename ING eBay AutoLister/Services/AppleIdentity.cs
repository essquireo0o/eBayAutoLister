using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace ING_eBay_AutoLister.Services;

/// <summary>What the Snapraisal app posts after Apple's own sign-in sheet has said yes.</summary>
/// <param name="IdentityToken">The identity JWT Apple handed the app.</param>
/// <param name="Nonce">The raw nonce the app generated. Apple was given its SHA-256, never this.</param>
/// <param name="Name">
/// What the person is called. Apple tells the app this once, on the first grant, and never puts it
/// in the token — so it is a label the client supplied and nothing is decided by it.
/// </param>
public sealed record AppleSignInRequest(string? IdentityToken, string? Nonce, string? Name);

/// <summary>Which check an Apple token failed. For the log and the tests; the caller sees a sentence.</summary>
public enum AppleTokenOutcome
{
    Valid,
    Malformed,
    UnknownKey,
    KeysUnavailable,
    BadSignature,
    WrongIssuer,
    WrongAudience,
    Expired,
    WrongNonce,
}

/// <param name="Subject">Apple's stable id for this person in this app. Set only when valid.</param>
/// <param name="Email">
/// The address Apple vouches for, possibly a private relay, and null when Apple withheld it or did
/// not mark it verified.
/// </param>
public sealed record AppleTokenResult(AppleTokenOutcome Outcome, string? Subject = null, string? Email = null)
{
    public bool IsValid => Outcome == AppleTokenOutcome.Valid;
}

/// <summary>
/// Decides whether a string is an identity token Apple issued, to this app, for this sign-in, just now.
/// </summary>
/// <remarks>
/// <para>
/// The signature is checked before a single claim is read, against a key fetched from Apple over
/// TLS, and the algorithm is fixed at RS256 here rather than taken from the token's header — a
/// verifier that lets the token choose is one that accepts <c>"alg":"none"</c>.
/// </para>
/// <para>
/// Each claim then closes a different hole: the issuer that it is Apple's, the audience that it was
/// issued to Snapraisal and not to some other app whose developer now holds it, the expiry that it
/// is not an old one, and the nonce that whoever is posting it is whoever started the sign-in.
/// </para>
/// </remarks>
public sealed class AppleIdentityVerifier
{
    public const string KeysUrl  = "https://appleid.apple.com/auth/keys";
    public const string Issuer   = "https://appleid.apple.com";
    /// <summary>
    /// The Snapraisal app's bundle id, which is what Apple puts in <c>aud</c> for a native app. It is
    /// <c>com.inglisting.snapworth</c>, the identifier registered in App Store Connect (Apple ID 6850348047),
    /// kept from before the rename. Not <c>com.ingmining.snapraisal</c>: that prefix names only the
    /// subscription products.
    /// </summary>
    public const string Audience = "com.inglisting.snapworth";

    /// <summary>
    /// The web Services ID (<c>Apple__WebServicesId</c>), what Apple puts in <c>aud</c> when somebody
    /// signs in with Apple on the website. Unset means the website shows no Apple button. Created by
    /// the owner in Apple Developer (Identifiers, Services IDs), in the same team as the app, so the
    /// same person gets the same Apple <c>sub</c> on the phone and the web and lands in one account.
    /// </summary>
    public const string WebServicesIdSetting = "Apple:WebServicesId";

    /// <summary>The configured web Services ID, or null.</summary>
    public static string? WebServicesIdFrom(Microsoft.Extensions.Configuration.IConfiguration configuration) =>
        configuration[WebServicesIdSetting] is { Length: > 0 } id ? id.Trim() : null;

    /// <summary>How long Apple's keys are used before they are asked for again.</summary>
    public static readonly TimeSpan KeyLifetime = TimeSpan.FromHours(24);

    /// <summary>
    /// The least time between two requests to Apple. A token can name any key id it likes, so
    /// without this a stranger posting made-up ones would have this server hammering Apple.
    /// </summary>
    public static readonly TimeSpan MinimumRefetchInterval = TimeSpan.FromSeconds(10);

    /// <summary>Apple's tokens are under 1 KB. Anything far past that is not one.</summary>
    private const int MaximumTokenLength = 8 * 1024;

    private sealed record KeySet(IReadOnlyDictionary<string, RSAParameters> Keys, DateTimeOffset FetchedAt);

    private readonly Func<CancellationToken, Task<string>> _fetchKeys;
    private readonly Func<DateTimeOffset> _clock;
    private readonly ILogger? _log;
    private readonly SemaphoreSlim _refreshing = new(1, 1);
    private readonly string? _webAudience;

    private volatile KeySet? _keys;
    private DateTimeOffset _lastAttempt = DateTimeOffset.MinValue; // guarded by _refreshing

    /// <param name="fetchKeys">Returns the JSON served at <see cref="KeysUrl"/>. Tests supply their own.</param>
    /// <param name="clock">Overridable so a test can expire a key set without waiting a day.</param>
    public AppleIdentityVerifier(Func<CancellationToken, Task<string>> fetchKeys,
                                 Func<DateTimeOffset>? clock = null, ILogger? log = null,
                                 string? webAudience = null)
    {
        _webAudience = string.IsNullOrWhiteSpace(webAudience) ? null : webAudience;
        _fetchKeys = fetchKeys;
        _clock     = clock ?? (() => DateTimeOffset.UtcNow);
        _log       = log;
    }

    /// <summary>The production verifier, reading Apple's published keys.</summary>
    public static AppleIdentityVerifier OverHttp(IHttpClientFactory clients, ILogger log, string? webAudience = null) => new(async ct =>
    {
        using var client = clients.CreateClient();
        client.Timeout = TimeSpan.FromSeconds(10);
        client.MaxResponseContentBufferSize = 64 * 1024;
        return await client.GetStringAsync(KeysUrl, ct);
    }, log: log, webAudience: webAudience);

    /// <summary>Checks a token. Never throws for anything the caller sent, and never logs any of it.</summary>
    public async Task<AppleTokenResult> VerifyAsync(string? identityToken, string? nonce, CancellationToken ct = default)
    {
        if (string.IsNullOrEmpty(identityToken) || identityToken.Length > MaximumTokenLength || string.IsNullOrEmpty(nonce))
            return new(AppleTokenOutcome.Malformed);

        var parts = identityToken.Split('.');
        if (parts.Length != 3) return new(AppleTokenOutcome.Malformed);

        byte[] signature;
        string? keyId;
        try
        {
            signature = Decode(parts[2]);
            using var header = JsonDocument.Parse(Decode(parts[0]));
            if (Text(header.RootElement, "alg") != "RS256") return new(AppleTokenOutcome.Malformed);
            keyId = Text(header.RootElement, "kid");
        }
        catch (Exception ex) when (ex is FormatException or JsonException) { return new(AppleTokenOutcome.Malformed); }

        if (string.IsNullOrEmpty(keyId)) return new(AppleTokenOutcome.Malformed);

        var (key, haveKeys) = await FindKeyAsync(keyId, ct);
        if (key is null) return new(haveKeys ? AppleTokenOutcome.UnknownKey : AppleTokenOutcome.KeysUnavailable);

        using (var rsa = RSA.Create(key.Value))
        {
            if (!rsa.VerifyData(Encoding.ASCII.GetBytes($"{parts[0]}.{parts[1]}"), signature,
                                HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1))
                return new(AppleTokenOutcome.BadSignature);
        }

        // Everything from here down is something Apple signed.
        try
        {
            using var document = JsonDocument.Parse(Decode(parts[1]));
            var claims = document.RootElement;

            if (Text(claims, "iss") != Issuer)   return new(AppleTokenOutcome.WrongIssuer);
            var aud = Text(claims, "aud");
            if (aud != Audience && (_webAudience is null || aud != _webAudience))
                return new(AppleTokenOutcome.WrongAudience);

            if (!claims.TryGetProperty("exp", out var exp) || exp.ValueKind != JsonValueKind.Number || !exp.TryGetInt64(out var expires))
                return new(AppleTokenOutcome.Malformed);
            if (expires <= _clock().ToUnixTimeSeconds()) return new(AppleTokenOutcome.Expired);

            var expected = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(nonce)));
            if (!Csrf.FixedTimeEquals(Text(claims, "nonce"), expected)) return new(AppleTokenOutcome.WrongNonce);

            var subject = Text(claims, "sub");
            if (string.IsNullOrWhiteSpace(subject)) return new(AppleTokenOutcome.Malformed);

            return new(AppleTokenOutcome.Valid, subject, EmailIsVerified(claims) ? Text(claims, "email") : null);
        }
        catch (Exception ex) when (ex is FormatException or JsonException) { return new(AppleTokenOutcome.Malformed); }
    }

    /// <summary>
    /// The named key, refetching when the set is stale or does not have it — which is how a key
    /// Apple rotated in this morning works without a restart.
    /// </summary>
    private async Task<(RSAParameters? Key, bool HaveKeys)> FindKeyAsync(string keyId, CancellationToken ct)
    {
        if (Current() is { } cached && cached.Keys.TryGetValue(keyId, out var hit)) return (hit, true);

        await _refreshing.WaitAsync(ct);
        try
        {
            // Again, because the caller ahead of this one may just have fetched it.
            if (Current() is { } fresh && fresh.Keys.TryGetValue(keyId, out hit)) return (hit, true);

            var now = _clock();
            if (now - _lastAttempt >= MinimumRefetchInterval)
            {
                _lastAttempt = now;
                try
                {
                    _keys = new KeySet(ParseKeys(await _fetchKeys(ct)), now);
                }
                catch (Exception ex) when (!ct.IsCancellationRequested)
                {
                    _log?.LogWarning(ex, "Could not read Apple's sign-in keys");
                }
            }
        }
        finally { _refreshing.Release(); }

        var keys = Current();
        return keys is not null && keys.Keys.TryGetValue(keyId, out hit) ? (hit, true) : (null, keys is not null);
    }

    private KeySet? Current() => _keys is { } keys && _clock() - keys.FetchedAt < KeyLifetime ? keys : null;

    private static Dictionary<string, RSAParameters> ParseKeys(string json)
    {
        using var document = JsonDocument.Parse(json);
        var keys = new Dictionary<string, RSAParameters>(StringComparer.Ordinal);
        foreach (var key in document.RootElement.GetProperty("keys").EnumerateArray())
        {
            if (Text(key, "kty") != "RSA" || Text(key, "kid") is not { Length: > 0 } id
                || Text(key, "n") is not { } modulus || Text(key, "e") is not { } exponent) continue;
            keys[id] = new RSAParameters { Modulus = Decode(modulus), Exponent = Decode(exponent) };
        }

        return keys.Count > 0 ? keys : throw new JsonException("Apple's key set held no RSA keys.");
    }

    /// <summary>Apple has sent this as both a boolean and the string "true".</summary>
    private static bool EmailIsVerified(JsonElement claims) =>
        claims.TryGetProperty("email_verified", out var verified)
        && (verified.ValueKind == JsonValueKind.True
            || (verified.ValueKind == JsonValueKind.String && verified.GetString() == "true"));

    private static string? Text(JsonElement element, string name) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out var value)
        && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    private static byte[] Decode(string base64Url) => System.Buffers.Text.Base64Url.DecodeFromChars(base64Url);
}
