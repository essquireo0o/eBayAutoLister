using ING_eBay_AutoLister.Models;
using Microsoft.AspNetCore.WebUtilities;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Xml.Linq;

namespace ING_eBay_AutoLister.Services;

public class EbayService(
    CredentialsStore creds,
    IHttpClientFactory httpClientFactory,
    ActionLog log,
    ServerBinding? serverBinding = null,
    EbayRedirect? ebayRedirect = null,
    EbayScopeOptions? scopeOptions = null,
    EbayRelayReturn? relayReturn = null,
    UserScope? userScope = null)
{
    /// <summary>
    /// Whose eBay sign-in this request is about: the signed-in account on a hosted deployment, the
    /// one seller on the desktop. A sign-in is started, awaited and finished by the same person, so
    /// both the session ledger and the status below are kept per owner — on a server, one process-wide
    /// answer is one seller being told about another seller's sign-in.
    /// </summary>
    private long? SignInOwner => (userScope ?? UserScope.Desktop).OwnerId;

    /// <summary>Which optional permissions this deployment's keyset may ask for.</summary>
    private EbayScopeOptions Scopes => scopeOptions ?? EbayScopeOptions.Default;

    /// <summary>
    /// Which app the relay sends the browser back to when this sign-in is done. Defaults to the
    /// desktop, so a caller that says nothing sends the bare state it always has.
    /// </summary>
    private EbayRelayReturn RelayReturn => relayReturn ?? EbayRelayReturn.Desktop;

    /// <summary>
    /// Where eBay returns a seller to. Not sent to eBay — the RuName is, see
    /// <see cref="GetOAuthRedirectUri"/> — but it is what the log and the status endpoint report,
    /// and on a hosted deployment it is not localhost. Defaults to the desktop address.
    /// </summary>
    private EbayRedirect Redirect => ebayRedirect ?? EbayRedirect.Desktop;

    private static readonly XNamespace EbayNs = "urn:ebay:apis:eBLBaseComponents";

    private static readonly JsonSerializerOptions _json = new()
    {
        WriteIndented = false,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };

    private string BaseUrl => creds.Get().EbaySandbox
        ? "https://api.sandbox.ebay.com"
        : "https://api.ebay.com";

    private string TradingEndpoint => creds.Get().EbaySandbox
        ? "https://api.sandbox.ebay.com/ws/api.dll"
        : "https://api.ebay.com/ws/api.dll";

    private string AuthUrl => creds.Get().EbaySandbox
        ? "https://auth.sandbox.ebay.com/oauth2/authorize"
        : "https://auth.ebay.com/oauth2/authorize";

    private string TokenUrl => creds.Get().EbaySandbox
        ? "https://api.sandbox.ebay.com/identity/v1/oauth2/token"
        : "https://api.ebay.com/identity/v1/oauth2/token";

    // ── OAuth authorization URL ───────────────────────────────────────────────

    /// <summary>Sign-in sessions handed out by this process. See <see cref="EbayOAuthSessionLedger"/>.</summary>
    private readonly EbayOAuthSessionLedger _sessions = new();

    private readonly object _signInSync = new();

    /// <summary>One status per owner. Keyed on -1 for work with nobody signed in on it.</summary>
    private readonly Dictionary<long, EbaySignInStatus> _signIn = [];

    /// <summary>
    /// Where the current (or last) eBay sign-in got to. Ages a pending sign-in out on read, so a
    /// seller who closed the consent tab eventually gets an answer instead of a spinner.
    /// </summary>
    public EbaySignInStatus SignInStatus
    {
        get
        {
            var owner = SignInOwner ?? -1;
            lock (_signInSync)
            {
                var current = _signIn.TryGetValue(owner, out var known) ? known : EbaySignInStatus.Idle;
                return _signIn[owner] = current.AgedAt(DateTimeOffset.UtcNow);
            }
        }
    }

    private EbaySignInStatus SetSignIn(EbaySignInStatus status)
    {
        var owner = SignInOwner ?? -1;
        lock (_signInSync) _signIn[owner] = status;
        return status;
    }

    /// <summary>
    /// True when <paramref name="state"/> names a sign-in that the account making this request
    /// started here, and that has not been finished or timed out.
    /// </summary>
    /// <remarks>
    /// What the direct callback asks before it spends eBay's code. Without it, a link of the form
    /// <c>/api/ebay/callback?code=…</c> connects whoever opens it to whichever eBay account the
    /// code was issued for — so somebody could sign in to their OWN eBay account, keep the link,
    /// and get a seller to open it: that seller's listings would then publish on the stranger's
    /// account. The relay path has always made this check (<see cref="CompleteRelaySignInAsync"/>).
    /// </remarks>
    public bool IsSignInStartedHere(string? state) =>
        _sessions.Check(EbayRelayReturn.SessionFrom(state), DateTimeOffset.UtcNow, SignInOwner) == EbaySessionCheck.Valid;

    /// <summary>
    /// Builds the eBay consent URL, or explains why it cannot be built.
    /// </summary>
    /// <remarks>
    /// Returns the problem rather than throwing, and rather than producing a URL anyway, because a
    /// dead-end URL costs the seller the whole consent flow before failing — and fails on eBay's
    /// side, where the wording blames the application and offers no fix. See
    /// <see cref="EbayAuthUrlCheck"/> for what has to line up.
    /// </remarks>
    public EbayAuthUrlResult CreateAuthorizationUrl(bool mobile = false, bool returnToApp = false)
    {
        var c = creds.Get();
        var problem = EbayAuthUrlCheck.Check(
            c.EbayClientId, c.EbayClientSecret, c.EbayRuName, c.EbaySandbox,
            // Only assert the binding once it has actually been checked: during startup, and in
            // tests, "not verified yet" is not the same as "bound to the wrong port".
            serverBinding is { Verified: true } ? serverBinding.Problem : null,
            Redirect.Uri);

        if (problem is not null)
        {
            log.Add("Warning", "eBay sign-in URL not built", $"{problem.Code}: {problem.Reason}");
            SetSignIn(new EbaySignInStatus(
                EbaySignInStage.Failed, problem.Code, problem.Reason, problem.NextAction,
                UpdatedAt: DateTimeOffset.UtcNow));
            return new EbayAuthUrlResult(null, problem);
        }

        // Random 32-hex-char session ID: eBay's state parameter, the relay's correlation key, and
        // this app's proof that the callback belongs to a sign-in it actually started.
        //
        // The ledger and the relay's pickup both key on this bare value. Only the copy that goes to
        // eBay carries the build's return suffix, and only the hosted build has one — see
        // EbayRelayReturn for why that letter is the whole difference between a hosted sign-in
        // finishing and one ending on a dead localhost tab.
        var session = Convert.ToHexString(System.Security.Cryptography.RandomNumberGenerator.GetBytes(16)).ToLower();
        var now = DateTimeOffset.UtcNow;
        _sessions.Issue(session, now, SignInOwner, mobile, returnToApp);

        SetSignIn(new EbaySignInStatus(
            EbaySignInStage.AwaitingConsent, "awaiting_consent",
            "Waiting for you to finish signing in and approve the permissions on eBay's page.",
            "Complete the eBay sign-in in the browser tab that just opened.",
            StartedAt: now, UpdatedAt: now));

        log.Add("Info", "eBay sign-in started",
            $"Environment: {(c.EbaySandbox ? "Sandbox" : "Production")}; " +
            $"scopes: {EbayAuthUrlCheck.ScopesFor(Scopes.IncludeNegotiation).Length}" +
            $"{(Scopes.IncludeNegotiation ? " (Send Offer included)" : "")}; " +
            $"eBay returns to whatever URL is registered against this RuName, which should be {Redirect.Uri}.");

        var consentUrl = EbayAuthUrlCheck.Build(AuthUrl, c.EbayClientId, GetOAuthRedirectUri(forceProduction: false),
            RelayReturn.StateFor(session), Scopes.IncludeNegotiation);
        if (mobile) consentUrl = Microsoft.AspNetCore.WebUtilities.QueryHelpers.AddQueryString(consentUrl, "prompt", "login");
        return new EbayAuthUrlResult(consentUrl, null, session);
    }

    public EbayOAuthSessionLedger.BrowserReturn QueueMobileRelayReturn(string? session, string? pickup) =>
        _sessions.QueueMobileReturn(EbayRelayReturn.SessionFrom(session), pickup, DateTimeOffset.UtcNow);

    public async Task<string> ClaimMobileRelayAsync(string? session, CancellationToken ct)
    {
        if (SignInOwner is not { } owner) return "expired";
        var (state, pickup) = _sessions.BeginMobileClaim(session, DateTimeOffset.UtcNow, owner);
        if (pickup is null)
            return state == "connected" && !StoredMobileGrantUsable() ? "expired" : state;
        try
        {
            var result = await CompleteRelaySignInAsync(session, pickup, ct);
            return result.Stage == EbaySignInStage.Connected && StoredMobileGrantUsable() ? "connected" : "failed";
        }
        finally
        {
            _sessions.EndMobileClaim(session, owner);
        }
    }

    private bool StoredMobileGrantUsable() => !string.IsNullOrWhiteSpace(creds.GetUserToken());

    // ── Finishing a DIRECT sign-in ────────────────────────────────────────────
    //
    // The direct callback — eBay straight back to /api/ebay/callback, no relay — did the token
    // exchange and then said nothing about it, so SignInStatus stayed on "awaiting consent" through
    // a sign-in that had already worked and, fifteen minutes later, aged itself into
    // "sign_in_abandoned". Nobody noticed while the desktop build's answer was a whole page reload
    // carrying ?ebay_connected=1. A hosted seller waiting in the tab they never left has nothing
    // else to read: this status IS the answer.

    /// <summary>Records a sign-in that finished through the direct callback.</summary>
    /// <param name="hasRefreshToken">
    /// False means eBay issued an access token and no refresh token — a connection that works for
    /// two hours and then stops. Reported as connected, because it is, with the catch named.
    /// </param>
    /// <param name="session">The <c>state</c> eBay echoed back, retired here so a link cannot be replayed.</param>
    public EbaySignInStatus MarkDirectSignInConnected(bool hasRefreshToken, string? session = null)
    {
        var now = DateTimeOffset.UtcNow;
        // eBay echoes state back exactly as it was sent, so on the hosted build this still has the
        // return suffix on it and the ledger — which keys on the bare session — would retire
        // nothing. See EbayRelayReturn.SessionFrom.
        session = EbayRelayReturn.SessionFrom(session);
        if (!string.IsNullOrWhiteSpace(session)) _sessions.Consume(session!, now);

        return SetSignIn(new EbaySignInStatus(
            EbaySignInStage.Connected,
            hasRefreshToken ? "connected" : "no_refresh_token",
            hasRefreshToken
                ? "Your eBay account is connected."
                : "eBay issued an access token but no refresh token, so this connection will stop working in about two hours.",
            hasRefreshToken
                ? "Nothing to do."
                : "Click Log into eBay again and approve the permissions without skipping any of eBay's screens.",
            SignInStatus.StartedAt ?? now, now));
    }

    /// <summary>Records a direct sign-in that ended without tokens. The message is shown to the seller.</summary>
    public EbaySignInStatus MarkDirectSignInFailed(string code, string message, string nextAction)
    {
        var now = DateTimeOffset.UtcNow;
        log.Add("Warning", "eBay sign-in did not complete", $"{code}: {message}");
        return SetSignIn(new EbaySignInStatus(
            EbaySignInStage.Failed, code, message, nextAction, SignInStatus.StartedAt ?? now, now));
    }

    // ── Finishing a relay sign-in ─────────────────────────────────────────────

    /// <summary>
    /// Completes the sign-in eBay bounced back through the relay: validates the session, collects
    /// the tokens from inglisting.com's pickup endpoint, and stores them.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Every ending here is bounded and named. Before this, the pickup was a single unbounded GET
    /// whose only outcomes were "worked", "pickup_failed" and "exception": a relay that was merely
    /// slow (the redirect routinely arrives before the relay has written the tokens down) failed
    /// permanently, and a relay that never answered left the request — and the browser tab — hanging
    /// on <see cref="HttpClient"/>'s 100-second default with nothing to show for it.
    /// </para>
    /// <para>
    /// The returned status is stored, so <c>/api/ebay/status</c> and the ConnectionDoctor can say
    /// what happened long after the redirect that caused it has been navigated away from.
    /// </para>
    /// </remarks>
    public async Task<EbaySignInStatus> CompleteRelaySignInAsync(
        string? session, string? pickup, CancellationToken ct = default)
    {
        var now = DateTimeOffset.UtcNow;
        var started = SignInStatus.StartedAt ?? now;

        // Defensive: the relay strips the return suffix before it redirects here, so this is
        // already bare. If a future relay stops doing that, the sign-in must still finish rather
        // than fail as a session this app never issued.
        session = EbayRelayReturn.SessionFrom(session);

        EbaySignInStatus Fail(string code, string message, string next, string? detail = null)
        {
            log.Add("Warning", "eBay sign-in did not complete", $"{code}: {message}");
            return SetSignIn(new EbaySignInStatus(
                EbaySignInStage.Failed, code, message, next, started, DateTimeOffset.UtcNow, detail));
        }

        switch (_sessions.Check(session, now, SignInOwner))
        {
            case EbaySessionCheck.Valid:
                break;

            case EbaySessionCheck.AlreadyUsed:
                // The same link opened twice — browser back button, a double redirect, a refresh.
                // If it worked the first time there is nothing wrong to report.
                if (!string.IsNullOrWhiteSpace(creds.GetRefreshToken()))
                    return SetSignIn(new EbaySignInStatus(
                        EbaySignInStage.Connected, "already_connected",
                        "That eBay sign-in had already been completed — the account is connected.",
                        "Nothing to do.", started, DateTimeOffset.UtcNow));

                return Fail("state_reused",
                    "This eBay sign-in link has already been used once, and no tokens were kept from it — a sign-in link works exactly once.",
                    "Click Connect eBay Account to start a fresh sign-in.");

            case EbaySessionCheck.Expired:
                return Fail("state_expired",
                    $"This eBay sign-in was started more than {EbayOAuthSessionLedger.Lifetime.TotalMinutes:0} minutes ago, so it has timed out and eBay's code is no longer good.",
                    "Click Connect eBay Account and complete the eBay screens without leaving them open.");

            default:
                return Fail("state_mismatch",
                    "eBay came back with a sign-in this copy of the app didn't start — most often because the app was restarted, or a second copy began the sign-in.",
                    "Click Connect eBay Account here and complete the sign-in without restarting the app.");
        }

        if (string.IsNullOrWhiteSpace(pickup))
            return Fail("no_pickup",
                "eBay's relay came back without the reference needed to collect the tokens, so there is nothing to fetch.",
                "Click Connect eBay Account to try the sign-in again.");

        SetSignIn(new EbaySignInStatus(
            EbaySignInStage.Exchanging, "exchanging",
            "Collecting your eBay tokens from the sign-in relay.",
            "This takes a few seconds — leave this tab open.", started, now));

        var (outcome, tokens, status, detail) = await FetchRelayTokensAsync(session!, pickup!, ct);

        switch (outcome)
        {
            case EbayPickupOutcome.Ready when tokens is not null:
                creds.SaveOAuthTokensFull(
                    tokens.AccessToken, tokens.RefreshToken,
                    tokens.ExpiresIn, tokens.RefreshTokenExpiresIn, tokens.TokenType);
                _sessions.Consume(session!, DateTimeOffset.UtcNow);

                // The write is read back, and this is not paranoia about disks. On the hosted build
                // the store writes to the row of whoever is signed in ON THIS REQUEST, and two of
                // its answers are silence: nobody signed in, and a row that would not decrypt. Both
                // drop the write on purpose (PerUserCredentialsSource) — which is right, because the
                // alternatives are writing one seller's eighteen-month grant into a shared record or
                // over a row that could not be read. What would be wrong is what came next: saying
                // "Connected". The pickup is one-time, so the tokens are already gone from the relay
                // by then, and the seller is left with a page claiming their eBay account is linked,
                // no tokens anywhere, and nothing to try again with.
                if (!StoredTokensMatch(tokens))
                    return Fail("tokens_not_stored",
                        "eBay issued the tokens and this app could not store them, so the connection was not kept. " +
                        "Nothing was written anywhere else — most often this means the sign-in finished without a " +
                        "signed-in account to attach it to.",
                        "Sign in to your account first, then click Connect eBay Account and complete the eBay screens again.");

                if (string.IsNullOrWhiteSpace(tokens.RefreshToken))
                {
                    // Usable for about two hours and then dead, with no way to renew it. Connected,
                    // but saying so without the caveat is how "it worked yesterday" happens.
                    log.Add("Warning", "eBay connected without a refresh token",
                        "Access token stored; nothing to renew it with when it expires.");
                    return SetSignIn(new EbaySignInStatus(
                        EbaySignInStage.Connected, "no_refresh_token",
                        "Connected, but eBay didn't issue a refresh token — this sign-in will stop working in about two hours.",
                        "Reconnect the eBay account and accept every permission on eBay's consent screen.",
                        started, DateTimeOffset.UtcNow));
                }

                log.Add("Info", "eBay connected", "Sign-in completed through the relay; tokens stored.");
                return SetSignIn(new EbaySignInStatus(
                    EbaySignInStage.Connected, "connected",
                    "Connected — eBay issued the access and refresh tokens and they are stored.",
                    "Nothing to do.", started, DateTimeOffset.UtcNow));

            case EbayPickupOutcome.Ready:
            case EbayPickupOutcome.Malformed:
                return Fail("pickup_malformed",
                    "The sign-in relay answered, but not with the token payload this app expects — it is most likely serving an error page.",
                    "Try connecting again in a few minutes. If it keeps happening, the relay on inglisting.com needs attention.",
                    detail);

            case EbayPickupOutcome.NotReady:
                return Fail("pickup_timeout",
                    $"eBay's relay never handed over the tokens within {EbayRelayPickup.TotalTimeout.TotalSeconds:0} seconds — it accepted the sign-in but has nothing stored for it.",
                    "Click Connect eBay Account to sign in again.", detail);

            case EbayPickupOutcome.Rejected:
                return Fail("pickup_rejected",
                    $"The sign-in relay refused to hand over the tokens (HTTP {status}) — this sign-in reference is not one it will honour.",
                    "Click Connect eBay Account to start a fresh sign-in.", detail);

            case EbayPickupOutcome.Unavailable:
                return Fail("relay_unavailable",
                    $"The sign-in relay on inglisting.com answered HTTP {status} — that is the relay failing, not your eBay account.",
                    "Try connecting again in a few minutes; nothing needs changing here.", detail);

            default:
                return Fail("relay_unreachable",
                    "The sign-in relay on inglisting.com could not be reached at all, so the tokens eBay issued couldn't be collected.",
                    "Check this machine's internet connection, then click Connect eBay Account again.", detail);
        }
    }

    /// <summary>
    /// True when the tokens just handed to the store can be read back out of it.
    /// </summary>
    /// <remarks>
    /// Reads through the same <see cref="CredentialsStore"/> the rest of the app publishes with, so
    /// what is proved is the thing that matters: the next request, from this same seller, will find
    /// this grant. The refresh token is what is checked when there is one — it is the connection —
    /// and the access token only when eBay issued no refresh token at all.
    /// </remarks>
    private bool StoredTokensMatch(EbayRelayTokens tokens)
    {
        try
        {
            return string.IsNullOrWhiteSpace(tokens.RefreshToken)
                ? string.Equals(creds.GetUserToken(), tokens.AccessToken.Trim(), StringComparison.Ordinal)
                : string.Equals(creds.GetRefreshToken(), tokens.RefreshToken.Trim(), StringComparison.Ordinal);
        }
        catch (Exception ex)
        {
            // A store that cannot even be read is not a store that kept anything.
            log.Add("Warning", "eBay tokens could not be read back after storing", ex.Message);
            return false;
        }
    }

    /// <summary>
    /// Polls the relay's pickup endpoint until it has the tokens, hits
    /// <see cref="EbayRelayPickup.TotalTimeout"/>, or gets an answer worth stopping on.
    /// </summary>
    private async Task<(EbayPickupOutcome Outcome, EbayRelayTokens? Tokens, int? Status, string? Detail)>
        FetchRelayTokensAsync(string session, string pickup, CancellationToken ct)
    {
        var url = EbayRelayPickup.Url(session, pickup);

        var deadline = DateTimeOffset.UtcNow + EbayRelayPickup.TotalTimeout;
        var attempts = 0;
        int? lastStatus = null;
        string? lastDetail = null;

        while (true)
        {
            attempts++;
            int? status = null;
            string? body = null;

            try
            {
                var client = httpClientFactory.CreateClient();
                client.Timeout = EbayRelayPickup.AttemptTimeout;
                using var res = await client.GetAsync(url, ct);
                status = (int)res.StatusCode;
                body = await res.Content.ReadAsStringAsync(ct);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                // The browser tab went away mid-pickup. Not a verdict on anything.
                return (EbayPickupOutcome.Unreachable, null, null, "The sign-in request was cancelled.");
            }
            catch (TaskCanceledException)
            {
                lastDetail = $"No answer within {EbayRelayPickup.AttemptTimeout.TotalSeconds:0}s.";
            }
            catch (HttpRequestException ex)
            {
                lastDetail = Shorten(ex.Message);
            }

            var outcome = EbayRelayPickup.Classify(status, body);
            lastStatus = status ?? lastStatus;
            if (status is not null) lastDetail = $"Relay answered HTTP {status} on attempt {attempts}.";

            if (outcome == EbayPickupOutcome.Ready)
            {
                EbayRelayPickup.TryReadTokens(body, out var tokens);
                return (EbayPickupOutcome.Ready, tokens, status, lastDetail);
            }

            // Only "not yet" and an unreachable relay are worth asking again — everything else is
            // an answer, and asking a second time would only delay reporting it.
            if (outcome is not (EbayPickupOutcome.NotReady or EbayPickupOutcome.Unreachable))
                return (outcome, null, status, lastDetail);

            if (DateTimeOffset.UtcNow + EbayRelayPickup.RetryDelay >= deadline)
                return (outcome, null, lastStatus, $"{lastDetail} Gave up after {attempts} attempt(s).");

            try { await Task.Delay(EbayRelayPickup.RetryDelay, ct); }
            catch (OperationCanceledException) { return (outcome, null, lastStatus, lastDetail); }
        }
    }

    private static string Shorten(string? text) =>
        string.IsNullOrWhiteSpace(text) ? "" : text.Length <= 160 ? text : text[..160] + "…";

    // ── Token exchange ────────────────────────────────────────────────────────

    public async Task<string> ExchangeCodeForTokenAsync(string code)
    {
        var result = await ExchangeCodeInternalAsync(code, forceProduction: false);
        return result.AccessToken;
    }

    public Task<EbayTokenExchangeResult> ExchangeCodeForTokenResultAsync(string code) =>
        ExchangeCodeInternalAsync(code, forceProduction: false);

    public async Task<EbayOAuthRedirectExchangeResult> ExchangeProductionRedirectUrlAsync(string redirectUrl)
    {
        var (code, state) = ParseProductionRedirectUrl(redirectUrl);
        log.Add("Info", "OAuth code extraction", $"Code present: {!string.IsNullOrWhiteSpace(code)}; State: {state ?? "(none)"}");

        EbayTokenExchangeResult tokenResult;
        try
        {
            tokenResult = await ExchangeCodeInternalAsync(code, forceProduction: true);
        }
        catch (Exception ex)
        {
            log.Add("Warning", "OAuth token exchange failed", ex.Message);
            throw;
        }

        var expiresAtUtc = tokenResult.ExpiresIn > 0
            ? DateTimeOffset.UtcNow.AddSeconds(tokenResult.ExpiresIn).ToString("u")
            : "unknown";
        log.Add("Info", "OAuth token exchange succeeded",
            $"Access token saved: {!string.IsNullOrWhiteSpace(tokenResult.AccessToken)}; " +
            $"Refresh token saved: {!string.IsNullOrWhiteSpace(tokenResult.RefreshToken)}; " +
            $"Expires at: {expiresAtUtc}; Token type: {tokenResult.TokenType}");

        var c2 = creds.Get();
        return new EbayOAuthRedirectExchangeResult(
            tokenResult.AccessToken, tokenResult.RefreshToken,
            tokenResult.ExpiresIn, tokenResult.RefreshTokenExpiresIn, tokenResult.TokenType,
            code, state ?? "", c2.EbayRuName ?? "", c2.EbayRuName ?? "");
    }

    private async Task<EbayTokenExchangeResult> ExchangeCodeInternalAsync(string code, bool forceProduction)
    {
        var c = creds.Get();
        if (string.IsNullOrWhiteSpace(c.EbayClientId))
            throw new InvalidOperationException("eBay Client ID is not configured.");
        if (string.IsNullOrWhiteSpace(c.EbayClientSecret))
            throw new InvalidOperationException("eBay Client Secret is not configured.");

        var redirectUri = GetOAuthRedirectUri(forceProduction);
        var client = httpClientFactory.CreateClient();
        var basicCreds = Convert.ToBase64String(Encoding.UTF8.GetBytes($"{c.EbayClientId}:{c.EbayClientSecret}"));
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Basic", basicCreds);
        client.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));

        var body = new FormUrlEncodedContent([
            new("grant_type", "authorization_code"),
            new("code", code),
            new("redirect_uri", redirectUri)
        ]);

        var tokenUrl = forceProduction
            ? "https://api.ebay.com/identity/v1/oauth2/token"
            : TokenUrl;

        var response = await client.PostAsync(tokenUrl, body);
        var responseBody = await response.Content.ReadAsStringAsync();

        log.Add(response.IsSuccessStatusCode ? "Info" : "Warning",
            $"Token exchange HTTP {(int)response.StatusCode}",
            response.IsSuccessStatusCode ? "Exchange succeeded" : responseBody);

        if (!response.IsSuccessStatusCode)
            throw new Exception($"eBay token exchange failed (HTTP {(int)response.StatusCode}): {responseBody}");

        using var doc = JsonDocument.Parse(responseBody);
        var accessToken      = doc.RootElement.TryGetProperty("access_token",             out var at)   ? at.GetString()   ?? "" : "";
        var refreshToken     = doc.RootElement.TryGetProperty("refresh_token",            out var rt)   ? rt.GetString()   ?? "" : "";
        var expiresIn        = doc.RootElement.TryGetProperty("expires_in",               out var exp)  ? exp.GetInt32()        : 0;
        var refreshExpiresIn = doc.RootElement.TryGetProperty("refresh_token_expires_in", out var rexp) ? rexp.GetInt32()       : 0;
        var tokenType        = doc.RootElement.TryGetProperty("token_type",               out var tt)   ? tt.GetString()   ?? "" : "";

        return new EbayTokenExchangeResult(accessToken, refreshToken, expiresIn, refreshExpiresIn, tokenType, redirectUri);
    }

    // ── Token refresh ─────────────────────────────────────────────────────────

    /// <summary>Ceiling on any single call to eBay's token endpoint.</summary>
    private static readonly TimeSpan TokenEndpointTimeout = TimeSpan.FromSeconds(30);

    /// <summary>
    /// Trades the stored refresh token for a fresh access token.
    /// </summary>
    /// <remarks>
    /// The stored refresh token is only ever destroyed here, and only when eBay explicitly says
    /// <c>invalid_grant</c>. Anything else — a timeout, a 5xx, a refused Client Secret, a bare 400 —
    /// leaves it exactly where it is and throws, so the next cycle tries again. See
    /// <see cref="EbayRefreshClassifier"/>: an 18-month grant that can only be replaced by the
    /// seller personally re-consenting is not something to discard on the strength of a bad minute.
    /// </remarks>
    private async Task<string> RefreshAccessTokenAsync(string refreshToken)
    {
        var c = creds.Get();
        if (string.IsNullOrWhiteSpace(c.EbayClientId) || string.IsNullOrWhiteSpace(c.EbayClientSecret))
            throw new EbayTokenRefreshException(null,
                "The eBay Client ID and Client Secret are needed to renew the sign-in, and one of them isn't set — the stored connection can't be renewed without them.",
                invalidGrant: false);

        var client = httpClientFactory.CreateClient();
        client.Timeout = TokenEndpointTimeout;
        var basicCreds = Convert.ToBase64String(Encoding.UTF8.GetBytes($"{c.EbayClientId}:{c.EbayClientSecret}"));
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Basic", basicCreds);
        client.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));

        var body = new FormUrlEncodedContent([
            new("grant_type", "refresh_token"),
            new("refresh_token", refreshToken)
        ]);

        HttpResponseMessage response;
        string responseBody;
        try
        {
            response = await client.PostAsync(TokenUrl, body);
            responseBody = await response.Content.ReadAsStringAsync();
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
        {
            // Nothing answered. This says nothing whatever about the grant, so the refresh token
            // stays put and this reads as the outage it is.
            log.Add("Warning", "Token refresh could not reach eBay", Shorten(ex.Message));
            throw new EbayTokenRefreshException(null,
                "eBay's token service couldn't be reached, so the sign-in couldn't be renewed. The stored connection has been left alone.",
                invalidGrant: false);
        }

        if (!response.IsSuccessStatusCode)
        {
            var status = (int)response.StatusCode;
            var failure = EbayRefreshClassifier.Classify(status, responseBody);
            log.Add("Warning", $"Token refresh HTTP {status}",
                failure == EbayRefreshFailure.InvalidGrant
                    ? "eBay reported invalid_grant — the stored eBay connection has been revoked or has expired."
                    : "eBay refused the renewal without revoking the grant; the stored refresh token has been kept.");

            if (failure == EbayRefreshFailure.InvalidGrant)
            {
                const string reason =
                    "eBay revoked this connection (invalid_grant) — the sign-in was cancelled at eBay, " +
                    "the password changed, or the 18-month grant ran out. Nothing but a fresh sign-in restores it.";
                creds.MarkEbayReauthRequired(reason);
                SetSignIn(new EbaySignInStatus(
                    EbaySignInStage.Failed, "invalid_grant", reason,
                    "Open Settings → eBay and click Connect eBay Account to sign in again.",
                    UpdatedAt: DateTimeOffset.UtcNow));

                throw new EbayTokenRefreshException(status, reason, invalidGrant: true);
            }

            // Typed because ConnectionDoctor has to tell "eBay refused this token" apart from "eBay
            // was not reachable" — one needs a re-login, the other needs nothing but a retry, and a
            // plain Exception makes them indistinguishable without parsing the message.
            throw new EbayTokenRefreshException(status,
                $"eBay refused to renew the sign-in (HTTP {status}) without saying the connection is revoked, so the stored connection has been kept and will be retried.",
                invalidGrant: false);
        }

        using var doc = JsonDocument.Parse(responseBody);
        var accessToken = doc.RootElement.TryGetProperty("access_token", out var at) ? at.GetString() ?? "" : "";
        var expiresIn   = doc.RootElement.TryGetProperty("expires_in",   out var exp) ? exp.GetInt32()      : 0;
        var tokenType   = doc.RootElement.TryGetProperty("token_type",   out var tt)  ? tt.GetString() ?? "" : "";

        if (string.IsNullOrWhiteSpace(accessToken))
            throw new EbayTokenRefreshException((int)response.StatusCode,
                "eBay accepted the renewal but returned no access token, so there is nothing to use. The stored connection has been kept.",
                invalidGrant: false);

        creds.SaveRefreshedAccessToken(accessToken, expiresIn);
        log.Add("Info", "Access token refreshed",
            $"Saved: true; Expires at: {(expiresIn > 0 ? DateTimeOffset.UtcNow.AddSeconds(expiresIn).ToString("u") : "unknown")}; Type: {tokenType}");

        return accessToken;
    }

    // ── Application (client_credentials) token — for Buy APIs that don't need a user login ──
    // NOTE: eBay grants client_credentials tokens all-or-nothing per requested scope string — if
    // any single scope isn't approved for the app, the ENTIRE token request fails. Marketplace
    // Insights requires special approval most dev accounts don't have, so it gets its own token
    // request/cache, separate from the base Buy API scope that Browse search always has access to.

    private string? _appToken;
    private DateTimeOffset _appTokenExpiry;

    private async Task<string> GetApplicationTokenAsync() =>
        await RequestApplicationTokenAsync(
            "https://api.ebay.com/oauth/api_scope https://api.ebay.com/oauth/api_scope/buy.marketplace.insights",
            () => _appToken, () => _appTokenExpiry,
            (t, e) => { _appToken = t; _appTokenExpiry = e; });

    private string? _browseAppToken;
    private DateTimeOffset _browseAppTokenExpiry;

    /// <summary>
    /// Browse API search BY PHOTO: eBay's own image matcher over live listings. Works on the plain application token
    /// (no extra approval), unlike Marketplace Insights. Returns the raw rows plus the price spread so a seller who
    /// just photographed something sees what the same thing is listed for right now.
    /// </summary>
    public async Task<object> SearchByImageAsync(byte[] image, int limit = 24, CancellationToken ct = default)
    {
        if (image.Length is < 1000 or > 5_000_000) throw new ArgumentException("Send a JPEG or PNG between 1 KB and 5 MB.");
        var token = await GetBrowseApplicationTokenAsync();
        var client = httpClientFactory.CreateClient();
        using var req = new HttpRequestMessage(HttpMethod.Post,
            $"https://api.ebay.com/buy/browse/v1/item_summary/search_by_image?limit={Math.Clamp(limit, 1, 50)}")
        {
            Content = new StringContent(JsonSerializer.Serialize(new { image = Convert.ToBase64String(image) }), Encoding.UTF8, "application/json")
        };
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        req.Headers.Add("X-EBAY-C-MARKETPLACE-ID", "EBAY_US");
        var res = await client.SendAsync(req, ct);
        var text = await res.Content.ReadAsStringAsync(ct);
        if (!res.IsSuccessStatusCode) throw new Exception($"eBay image search failed (HTTP {(int)res.StatusCode}): {text}");
        using var doc = JsonDocument.Parse(text);
        var items = new List<object>(); var prices = new List<decimal>();
        if (doc.RootElement.TryGetProperty("itemSummaries", out var rows) && rows.ValueKind == JsonValueKind.Array)
            foreach (var r in rows.EnumerateArray())
            {
                decimal? price = r.TryGetProperty("price", out var pr) && pr.TryGetProperty("value", out var pv)
                                 && decimal.TryParse(pv.GetString(), System.Globalization.NumberStyles.Any, System.Globalization.CultureInfo.InvariantCulture, out var d) ? d : null;
                if (price is > 0m) prices.Add(price.Value);
                items.Add(new
                {
                    itemId = r.TryGetProperty("itemId", out var id) ? id.GetString() : null,
                    title = r.TryGetProperty("title", out var ti) ? ti.GetString() : null,
                    price,
                    condition = r.TryGetProperty("condition", out var co) ? co.GetString() : null,
                    image = r.TryGetProperty("image", out var im) && im.TryGetProperty("imageUrl", out var iu) ? iu.GetString() : null,
                    url = r.TryGetProperty("itemWebUrl", out var wu) ? wu.GetString() : null,
                });
            }
        prices.Sort();
        decimal? median = prices.Count == 0 ? null : prices.Count % 2 == 1 ? prices[prices.Count / 2] : (prices[prices.Count / 2 - 1] + prices[prices.Count / 2]) / 2m;
        return new { count = items.Count, low = prices.Count > 0 ? prices[0] : (decimal?)null, median, high = prices.Count > 0 ? prices[^1] : (decimal?)null, items };
    }

    /// <summary>Browse API getItem: the full live listing (specifics, shipping, seller, all photos) for one item id.</summary>
    public async Task<string> GetBrowseItemAsync(string itemId, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(itemId) || itemId.Length > 60 || itemId.Any(ch => !(char.IsLetterOrDigit(ch) || ch is '|' or '-' or '_')))
            throw new ArgumentException("That is not an eBay item id.");
        var token = await GetBrowseApplicationTokenAsync();
        var client = httpClientFactory.CreateClient();
        using var req = new HttpRequestMessage(HttpMethod.Get, "https://api.ebay.com/buy/browse/v1/item/" + Uri.EscapeDataString(itemId));
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        req.Headers.Add("X-EBAY-C-MARKETPLACE-ID", "EBAY_US");
        var res = await client.SendAsync(req, ct);
        var text = await res.Content.ReadAsStringAsync(ct);
        if (!res.IsSuccessStatusCode) throw new Exception($"eBay item lookup failed (HTTP {(int)res.StatusCode}): {text}");
        return text;
    }

    private async Task<string> GetBrowseApplicationTokenAsync() =>
        await RequestApplicationTokenAsync(
            "https://api.ebay.com/oauth/api_scope",
            () => _browseAppToken, () => _browseAppTokenExpiry,
            (t, e) => { _browseAppToken = t; _browseAppTokenExpiry = e; });

    private async Task<string> RequestApplicationTokenAsync(
        string scope, Func<string?> getCached, Func<DateTimeOffset> getExpiry, Action<string, DateTimeOffset> setCached)
    {
        var cached = getCached();
        if (!string.IsNullOrWhiteSpace(cached) && DateTimeOffset.UtcNow < getExpiry())
            return cached;

        var c = creds.Get();
        if (string.IsNullOrWhiteSpace(c.EbayClientId) || string.IsNullOrWhiteSpace(c.EbayClientSecret))
            throw new InvalidOperationException("eBay ClientId/ClientSecret not configured — cannot request an application token.");

        var client = httpClientFactory.CreateClient();
        var basicCreds = Convert.ToBase64String(Encoding.UTF8.GetBytes($"{c.EbayClientId}:{c.EbayClientSecret}"));
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Basic", basicCreds);
        client.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));

        var body = new FormUrlEncodedContent([
            new("grant_type", "client_credentials"),
            new("scope", scope)
        ]);

        var response = await client.PostAsync(TokenUrl, body);
        var responseBody = await response.Content.ReadAsStringAsync();
        if (!response.IsSuccessStatusCode)
            throw new Exception($"eBay application token request failed (HTTP {(int)response.StatusCode}): {responseBody}");

        using var doc = JsonDocument.Parse(responseBody);
        var accessToken = doc.RootElement.GetProperty("access_token").GetString() ?? "";
        var expiresIn   = doc.RootElement.TryGetProperty("expires_in", out var exp) ? exp.GetInt32() : 3600;

        setCached(accessToken, DateTimeOffset.UtcNow.AddSeconds(expiresIn - 60));
        return accessToken;
    }

    // ── Recently-sold comps (Marketplace Insights API — last 90 days) ────────

    // eBay's q= param matches each word independently, in any order, anywhere in the title —
    // "graphics card" un-quoted also matches "Vintage Business Cards ... Graphic..." or
    // "... Safety Card ... Graphics". Quoting forces it to require the phrase together, which
    // is what eBay's own site does by default under its relevance-ranked "Best Match" sort.
    private static string QuotePhrase(string term) =>
        term.Contains(' ') ? $"\"{term.Replace("\"", "")}\"" : term;

    public async Task<SoldCompsResult> SearchSoldCompsAsync(string query, int daysBack = 60)
    {
        var token = await GetApplicationTokenAsync();
        var client = httpClientFactory.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        client.DefaultRequestHeaders.Add("X-EBAY-C-MARKETPLACE-ID", "EBAY_US");

        var url = "https://api.ebay.com/buy/marketplace_insights/v1_beta/item_sales/search" +
                   $"?q={Uri.EscapeDataString(QuotePhrase(query))}&limit=50";

        var response = await client.GetAsync(url);
        var responseBody = await response.Content.ReadAsStringAsync();
        if (!response.IsSuccessStatusCode)
            throw new Exception($"Marketplace Insights request failed (HTTP {(int)response.StatusCode}): {responseBody}");

        using var doc = JsonDocument.Parse(responseBody);
        var result = new SoldCompsResult { Query = query };
        var cutoff = DateTimeOffset.UtcNow.AddDays(-daysBack);

        if (doc.RootElement.TryGetProperty("itemSales", out var sales))
        {
            foreach (var item in sales.EnumerateArray())
            {
                var soldDateStr = item.TryGetProperty("lastSoldDate", out var lsd) ? lsd.GetString() : null;
                if (!DateTimeOffset.TryParse(soldDateStr, out var soldDate)) continue;
                if (soldDate < cutoff) continue;

                var price = item.TryGetProperty("lastSoldPrice", out var lp) &&
                            lp.TryGetProperty("value", out var pv) &&
                            decimal.TryParse(pv.GetString(), out var pVal) ? pVal : 0;

                result.Items.Add(new SoldComp
                {
                    Title    = item.TryGetProperty("title", out var t) ? t.GetString() ?? "" : "",
                    Price    = price,
                    SoldDate = soldDate.UtcDateTime,
                    Url      = item.TryGetProperty("itemWebUrl", out var u) ? u.GetString() ?? "" : "",
                    ImageUrl = item.TryGetProperty("image", out var img) && img.TryGetProperty("imageUrl", out var iu) ? iu.GetString() ?? "" : ""
                });
            }
        }

        if (result.Items.Count > 0)
        {
            var prices = result.Items.Select(i => i.Price).Where(p => p > 0).OrderBy(p => p).ToList();
            result.Count   = prices.Count;
            result.Average = prices.Count > 0 ? Math.Round(prices.Average(), 2) : 0;
            result.Median  = prices.Count > 0 ? prices[prices.Count / 2] : 0;
            result.Min     = prices.Count > 0 ? prices[0] : 0;
            result.Max     = prices.Count > 0 ? prices[^1] : 0;
        }

        return result;
    }

    // ── Live listings ending soon (Browse API — public search, no special approval needed) ──

    /// <param name="sortOverride">
    /// eBay's own sort key, when the caller needs one the default wouldn't pick. The auction sniper
    /// sweeps Buy It Nows with <c>price</c> (cheapest first, shipping included) because an
    /// underpriced fixed-price listing is by definition at the bottom of that order, while
    /// "newly listed" would return the most recent 50 regardless of price.
    /// </param>
    public async Task<List<EbayOpportunityItem>> SearchEndingSoonAsync(
        string query, int minFeedback = 0, int limit = 50, string? category = null,
        string? condition = null, decimal? minPrice = null, decimal? maxPrice = null, string listingType = "AUCTION",
        string? sortOverride = null, string? itemLocationCountry = null)
    {
        var token = await GetBrowseApplicationTokenAsync();
        var client = httpClientFactory.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        client.DefaultRequestHeaders.Add("X-EBAY-C-MARKETPLACE-ID", "EBAY_US");

        // Auctions sort by soonest-ending (the whole "flip before it ends" premise); fixed-price
        // listings have no meaningful end time, so mixing them in switches sort to newly listed.
        var buyingOptions = listingType switch
        {
            "FIXED_PRICE" => "FIXED_PRICE",
            // Only listings that take offers. An Auto-Buy Best Offer rule that searched FIXED_PRICE
            // spent its matches on listings with no offer button, each one refused and remembered.
            "BEST_OFFER"  => "BEST_OFFER",
            "BOTH"        => "AUCTION|FIXED_PRICE",
            _             => "AUCTION"
        };
        var sort = !string.IsNullOrWhiteSpace(sortOverride)
            ? sortOverride
            : listingType == "AUCTION" ? "endingSoonest" : "newlyListed";

        var filters = new List<string> { $"buyingOptions:{{{buyingOptions}}}" };

        var conditionIds = condition?.ToUpperInvariant() switch
        {
            "NEW"         => "1000|1500",
            "USED"        => "3000|4000|5000|6000",
            "REFURBISHED" => "2000|2500",
            "FOR_PARTS"   => "7000",
            _             => null
        };
        if (conditionIds is not null)
            filters.Add($"conditionIds:{{{conditionIds}}}");

        // Where the item ships from. Auto-Buy asks for US only: an overseas seller's "free shipping"
        // is weeks and customs, and a rule that spends money on its own should not find that out.
        if (!string.IsNullOrWhiteSpace(itemLocationCountry))
            filters.Add($"itemLocationCountry:{itemLocationCountry.Trim().ToUpperInvariant()}");

        if (minPrice.HasValue || maxPrice.HasValue)
        {
            var lo = minPrice?.ToString(System.Globalization.CultureInfo.InvariantCulture) ?? "";
            var hi = maxPrice?.ToString(System.Globalization.CultureInfo.InvariantCulture) ?? "";
            filters.Add($"price:[{lo}..{hi}]");
            filters.Add("priceCurrency:USD");
        }

        // No real category taxonomy lookup — folding it into the free-text query is good enough
        // to narrow results without a separate eBay Taxonomy API integration.
        var q = string.IsNullOrWhiteSpace(category) ? QuotePhrase(query) : $"{QuotePhrase(query)} {QuotePhrase(category)}";

        // Best Match is selected by sending no sort parameter at all, so the sentinel drops the
        // whole query segment rather than passing a value the Browse API would reject.
        var sortPart = sort == EbayScanFilters.BestMatch ? "" : $"&sort={sort}";

        // Browse returns at most 200 rows per page and exposes at most 10,000 rows from one result
        // set. `limit` is this method's TOTAL requested sweep, not the page size: the Opportunity
        // Finder asks for the full 10,000 and follows `next` until eBay says there is no next page.
        // Small callers (the sniper, competition checks) still make their single 1/25/50-row call.
        const int apiPageSize = 200;
        const int apiResultCeiling = 10_000;
        var wanted = Math.Clamp(limit, 1, apiResultCeiling);
        var pageSize = Math.Min(apiPageSize, wanted);

        string Url(string keywords) => "https://api.ebay.com/buy/browse/v1/item_summary/search" +
                   $"?q={Uri.EscapeDataString(keywords)}&filter={Uri.EscapeDataString(string.Join(",", filters))}{sortPart}&limit={pageSize}&offset=0";

        async Task<string> FetchAsync(string url)
        {
            var response = await client.GetAsync(url);
            var text = await response.Content.ReadAsStringAsync();
            if (!response.IsSuccessStatusCode)
                throw new Exception($"eBay listing search failed (HTTP {(int)response.StatusCode}): {text}");
            return text;
        }

        var body = await FetchAsync(Url(q));

        // QuotePhrase turns any multi-word search into an EXACT-PHRASE match, and eBay answers a
        // phrase that appears in no title with a flat zero. Measured on the live Browse API:
        //
        //     miners cryptocurrency    ->  903 results
        //     "miners cryptocurrency"  ->    0 results
        //
        // Word order inside listing titles is not the seller's to predict — "cryptocurrency miners"
        // and "miners cryptocurrency" are one search to a person and two to eBay. So when the
        // quoted form finds nothing, fall back to the plain words, which eBay ANDs together. The
        // quoted form is still tried first: where the phrase does exist it is the tighter answer.
        if (!body.Contains("\"itemSummaries\"", StringComparison.Ordinal) && q.Contains('"'))
        {
            var retryBody = await FetchAsync(Url(q.Replace("\"", "")));
            if (retryBody.Contains("\"itemSummaries\"", StringComparison.Ordinal))
            {
                log.Add("Info", "eBay search widened",
                    $"Nothing matched the exact phrase \"{query}\" — searched the words separately instead.");
                body = retryBody;
            }
        }

        var items = new List<EbayOpportunityItem>(Math.Min(wanted, 1_000));
        var examined = 0;
        var pages = 0;
        while (true)
        {
            using var doc = JsonDocument.Parse(body);
            if (!doc.RootElement.TryGetProperty("itemSummaries", out var summaries) ||
                summaries.ValueKind != JsonValueKind.Array || summaries.GetArrayLength() == 0)
                break;

            pages++;
            var remaining = wanted - examined;
            var pageItems = summaries.EnumerateArray().Take(remaining).ToList();
            examined += pageItems.Count;

            foreach (var item in pageItems)
            {
                var seller = item.TryGetProperty("seller", out var s) ? s : default;
                var feedbackScore = seller.ValueKind == JsonValueKind.Object &&
                                     seller.TryGetProperty("feedbackScore", out var fs) &&
                                     fs.TryGetInt32(out var fsVal) ? fsVal : 0;
                if (feedbackScore < minFeedback) continue;

                // Auction items with no bids yet often have no "price" — the real current price
                // lives in currentBidPrice instead. Fall back to that so $0 doesn't show for them.
                var price = item.TryGetProperty("price", out var p) &&
                            p.TryGetProperty("value", out var pv) &&
                            decimal.TryParse(pv.GetString(), out var priceVal) ? priceVal : 0;
                if (price == 0 && item.TryGetProperty("currentBidPrice", out var cbp) &&
                    cbp.TryGetProperty("value", out var cbv) &&
                    decimal.TryParse(cbv.GetString(), out var cbVal))
                    price = cbVal;

                DateTime? endDate = item.TryGetProperty("itemEndDate", out var ed) &&
                                    DateTimeOffset.TryParse(ed.GetString(), out var edVal)
                                    ? edVal.UtcDateTime : null;

                // Cheapest shipping option's cost — used to compare buyer's real total cost
                // (price + shipping) against sold comps, not just the listed price alone. Whether one
                // was quoted at all is carried separately: no shippingOptions block means the cost is
                // unknown, and treating unknown as free is how a buy-side estimate quietly loses money.
                var shippingCost = 0m;
                var shippingStated = false;
                if (item.TryGetProperty("shippingOptions", out var shipOpts) && shipOpts.ValueKind == JsonValueKind.Array)
                {
                    foreach (var opt in shipOpts.EnumerateArray())
                    {
                        if (opt.TryGetProperty("shippingCost", out var sc) &&
                            sc.TryGetProperty("value", out var scv) &&
                            decimal.TryParse(scv.GetString(), out var scVal))
                        {
                            shippingCost = scVal;
                            shippingStated = true;
                            break;
                        }
                    }
                }

                items.Add(new EbayOpportunityItem
                {
                    Title               = item.TryGetProperty("title", out var t) ? t.GetString() ?? "" : "",
                    Price               = price,
                    ShippingCost        = shippingCost,
                    ShippingStated      = shippingStated,
                    Url                 = item.TryGetProperty("itemWebUrl", out var u) ? u.GetString() ?? "" : "",
                    ImageUrl            = item.TryGetProperty("image", out var img) && img.TryGetProperty("imageUrl", out var iu) ? iu.GetString() ?? "" : "",
                    EndDate             = endDate,
                    SellerUsername      = seller.ValueKind == JsonValueKind.Object && seller.TryGetProperty("username", out var un) ? un.GetString() ?? "" : "",
                    SellerFeedbackScore = feedbackScore,
                    SellerFeedbackPercent = seller.ValueKind == JsonValueKind.Object &&
                                            seller.TryGetProperty("feedbackPercentage", out var fp) &&
                                            decimal.TryParse(fp.GetString(), out var fpVal) ? fpVal : null,
                    BuyingOption        = item.TryGetProperty("buyingOptions", out var bo) && bo.GetArrayLength() > 0 ? bo[0].GetString() ?? "" : "",
                    BidCount            = item.TryGetProperty("bidCount", out var bc) && bc.TryGetInt32(out var bcVal) ? bcVal : 0,
                    ItemId              = item.TryGetProperty("legacyItemId", out var lid) ? lid.GetString() ?? ""
                                          : item.TryGetProperty("itemId", out var iid) ? iid.GetString() ?? "" : "",
                    Condition           = item.TryGetProperty("condition", out var cnd) ? cnd.GetString() ?? "" : "",
                });
            }

            if (examined >= wanted ||
                !doc.RootElement.TryGetProperty("next", out var next) ||
                next.ValueKind != JsonValueKind.String || string.IsNullOrWhiteSpace(next.GetString()))
                break;

            // eBay explicitly recommends following `next` rather than paginating from `total`,
            // because totals can shift while listings are added and ended. Only its own Browse API
            // continuation is accepted; a malformed response must never turn this client into an
            // arbitrary-URL fetcher.
            var nextUrl = next.GetString()!;
            if (!Uri.TryCreate(nextUrl, UriKind.Absolute, out var nextUri) ||
                nextUri.Scheme != Uri.UriSchemeHttps ||
                !string.Equals(nextUri.Host, "api.ebay.com", StringComparison.OrdinalIgnoreCase))
                throw new Exception("eBay listing search returned an invalid continuation URL.");

            body = await FetchAsync(nextUrl);
        }

        if (pages > 1)
            log.Add("Info", "eBay full listing sweep", $"Read {examined:N0} listings across {pages} page(s) for \"{query}\".");

        return items;
    }

    // Cheap "how many are actually listed right now" check for the Low Competition insight —
    // limit=1 means eBay still returns the real total match count without paying for a full
    // page of results, and it's a normal Browse API call (not Terapeak), so it costs nothing
    // against the scrape budget.
    public async Task<int> GetActiveListingCountAsync(string query, string? category = null)
    {
        var token = await GetBrowseApplicationTokenAsync();
        var client = httpClientFactory.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        client.DefaultRequestHeaders.Add("X-EBAY-C-MARKETPLACE-ID", "EBAY_US");

        var q = string.IsNullOrWhiteSpace(category) ? QuotePhrase(query) : $"{QuotePhrase(query)} {QuotePhrase(category)}";
        var url = "https://api.ebay.com/buy/browse/v1/item_summary/search" +
                   $"?q={Uri.EscapeDataString(q)}&filter={Uri.EscapeDataString("buyingOptions:{AUCTION|FIXED_PRICE}")}&limit=1";

        var response = await client.GetAsync(url);
        if (!response.IsSuccessStatusCode) return 0;

        var body = await response.Content.ReadAsStringAsync();
        using var doc = JsonDocument.Parse(body);
        return doc.RootElement.TryGetProperty("total", out var total) && total.TryGetInt32(out var totalVal) ? totalVal : 0;
    }

    // Browse API's item_summary/search always requires q/category_ids/epid/gtin — there is no way
    // to ask it for "everything a seller has" without also supplying a keyword (confirmed live:
    // filter=sellers alone comes back "errorId 12001 ... must have a valid q ..."). eBay's newer
    // Finding API (svcs.ebay.com) — the traditional way to do a keyword-less Seller lookup — is
    // returning a blanket 503 from eBay's edge for every request now (verified directly, not an
    // auth/params issue on this end), so it's gone too. Trading API's GetSellerList is what's
    // left: it accepts a UserID for ANY seller (not just the caller's own account, confirmed live
    // against a real third-party seller) and needs no extra credential beyond the same IAF token
    // GetListingsAsync already uses.
    public async Task<List<EbayOpportunityItem>> SearchBySellerAsync(
        string sellerUsername, int limit = 50, string? condition = null,
        decimal? minPrice = null, decimal? maxPrice = null, string listingType = "BOTH")
    {
        var c = creds.Get();
        var token = await GetOrRefreshTokenAsync();
        var entriesPerPage = Math.Clamp(limit, 1, 200);
        var sellerFeedbackScore = await GetSellerFeedbackScoreAsync(sellerUsername, token, c);

        // Filter by EndTime, not StartTime: GTC (Good 'Til Cancelled) listings — most of an
        // established seller's active inventory — keep their original StartTime but roll
        // EndTime forward on every auto-renewal, so a StartTime window only ever catches
        // listings created recently. An EndTime window from "now" out to +119 days catches
        // every currently-active listing regardless of how long ago it was first listed,
        // since an ended listing's EndTime is always in the past.
        var xml =
            $"""
            <?xml version="1.0" encoding="utf-8"?>
            <GetSellerListRequest xmlns="urn:ebay:apis:eBLBaseComponents">
              <UserID>{System.Security.SecurityElement.Escape(sellerUsername)}</UserID>
              <EndTimeFrom>{DateTime.UtcNow:o}</EndTimeFrom>
              <EndTimeTo>{DateTime.UtcNow.AddDays(119):o}</EndTimeTo>
              <Pagination>
                <EntriesPerPage>{entriesPerPage}</EntriesPerPage>
                <PageNumber>1</PageNumber>
              </Pagination>
              <GranularityLevel>Fine</GranularityLevel>
              <DetailLevel>ReturnAll</DetailLevel>
            </GetSellerListRequest>
            """;

        var client = httpClientFactory.CreateClient();
        var request = new HttpRequestMessage(HttpMethod.Post, TradingEndpoint)
        {
            Content = new StringContent(xml, Encoding.UTF8, "text/xml")
        };
        request.Headers.Add("X-EBAY-API-SITEID", "0");
        request.Headers.Add("X-EBAY-API-COMPATIBILITY-LEVEL", "967");
        request.Headers.Add("X-EBAY-API-CALL-NAME", "GetSellerList");
        request.Headers.Add("X-EBAY-API-APP-NAME",  c.EbayClientId);
        request.Headers.Add("X-EBAY-API-DEV-NAME",  c.EbayDevId);
        request.Headers.Add("X-EBAY-API-CERT-NAME", c.EbayClientSecret);
        request.Headers.Add("X-EBAY-API-IAF-TOKEN", token);

        var response = await client.SendAsync(request);
        var xmlBody  = await response.Content.ReadAsStringAsync();
        if (!response.IsSuccessStatusCode)
            throw new Exception($"eBay seller search HTTP {(int)response.StatusCode}: {xmlBody[..Math.Min(500, xmlBody.Length)]}");

        var doc  = XDocument.Parse(xmlBody);
        var root = doc.Root ?? throw new Exception("Empty response from eBay seller search.");
        var ack  = root.Element(EbayNs + "Ack")?.Value ?? "";
        if (ack is "Failure")
        {
            var errors = root.Descendants(EbayNs + "Errors")
                .Select(e => $"[{e.Element(EbayNs + "ErrorCode")?.Value}] {e.Element(EbayNs + "ShortMessage")?.Value}")
                .ToList();
            throw new Exception($"eBay seller search failed: {string.Join("; ", errors)}");
        }

        var minPriceFilter = minPrice ?? 0m;
        var maxPriceFilter = maxPrice ?? decimal.MaxValue;
        var items = new List<EbayOpportunityItem>();

        foreach (var item in root.Descendants(EbayNs + "Item"))
        {
            var listingDetails = item.Element(EbayNs + "ListingDetails");
            var sellingStatus  = item.Element(EbayNs + "SellingStatus");
            var shippingCost   = item.Element(EbayNs + "ShippingDetails")?
                .Element(EbayNs + "ShippingServiceOptions")?
                .Element(EbayNs + "ShippingServiceCost")?.Value;

            var priceStr = sellingStatus?.Element(EbayNs + "ConvertedCurrentPrice")?.Value
                         ?? sellingStatus?.Element(EbayNs + "CurrentPrice")?.Value;
            decimal.TryParse(priceStr, System.Globalization.NumberStyles.Any, System.Globalization.CultureInfo.InvariantCulture, out var price);
            if (price < minPriceFilter || price > maxPriceFilter) continue;

            decimal.TryParse(shippingCost, System.Globalization.NumberStyles.Any, System.Globalization.CultureInfo.InvariantCulture, out var shipCost);

            var rawListingType = item.Element(EbayNs + "ListingType")?.Value ?? "";
            var buyingOption = rawListingType.Contains("Auction", StringComparison.OrdinalIgnoreCase) ? "AUCTION" : "FIXED_PRICE";
            if (listingType == "AUCTION" && buyingOption != "AUCTION") continue;
            if (listingType == "FIXED_PRICE" && buyingOption != "FIXED_PRICE") continue;

            if (!string.IsNullOrWhiteSpace(condition))
            {
                var conditionDisplay = item.Element(EbayNs + "ConditionDisplayName")?.Value ?? "";
                var matchesCondition = condition.ToUpperInvariant() switch
                {
                    "NEW"         => conditionDisplay.Contains("New", StringComparison.OrdinalIgnoreCase),
                    "USED"        => conditionDisplay.Contains("Used", StringComparison.OrdinalIgnoreCase) || conditionDisplay.Contains("Pre-owned", StringComparison.OrdinalIgnoreCase),
                    "REFURBISHED" => conditionDisplay.Contains("Refurbished", StringComparison.OrdinalIgnoreCase) || conditionDisplay.Contains("Certified", StringComparison.OrdinalIgnoreCase),
                    "FOR_PARTS"   => conditionDisplay.Contains("parts", StringComparison.OrdinalIgnoreCase) || conditionDisplay.Contains("not working", StringComparison.OrdinalIgnoreCase),
                    _             => true
                };
                if (!matchesCondition) continue;
            }

            DateTime? endDate = DateTime.TryParse(listingDetails?.Element(EbayNs + "EndTime")?.Value,
                null, System.Globalization.DateTimeStyles.AdjustToUniversal | System.Globalization.DateTimeStyles.AssumeUniversal, out var edVal)
                ? edVal : null;

            int.TryParse(sellingStatus?.Element(EbayNs + "BidCount")?.Value, out var bidCount);

            items.Add(new EbayOpportunityItem
            {
                Title               = item.Element(EbayNs + "Title")?.Value ?? "",
                Price               = price,
                ShippingCost        = shipCost,
                ShippingStated      = !string.IsNullOrWhiteSpace(shippingCost),
                ItemId              = item.Element(EbayNs + "ItemID")?.Value ?? "",
                Condition           = item.Element(EbayNs + "ConditionDisplayName")?.Value ?? "",
                Url                 = listingDetails?.Element(EbayNs + "ViewItemURL")?.Value ?? "",
                ImageUrl            = item.Element(EbayNs + "PictureDetails")?.Element(EbayNs + "GalleryURL")?.Value ?? "",
                EndDate             = endDate,
                SellerUsername      = sellerUsername,
                SellerFeedbackScore = sellerFeedbackScore,
                BuyingOption        = buyingOption,
                BidCount            = bidCount,
            });
        }

        return items;
    }

    // GetSellerList's <Seller> block describes the API caller's own account, not the seller
    // being queried, so it can't be used for a third-party seller's feedback score. GetUser
    // takes any UserID and returns that account's real <FeedbackScore>. Best-effort: a failure
    // here shouldn't fail the whole seller search, it just means trust scoring falls back to 0.
    private async Task<int> GetSellerFeedbackScoreAsync(string sellerUsername, string token, Credentials c)
    {
        try
        {
            var xml =
                $"""
                <?xml version="1.0" encoding="utf-8"?>
                <GetUserRequest xmlns="urn:ebay:apis:eBLBaseComponents">
                  <UserID>{System.Security.SecurityElement.Escape(sellerUsername)}</UserID>
                  <DetailLevel>ReturnAll</DetailLevel>
                </GetUserRequest>
                """;

            var client = httpClientFactory.CreateClient();
            var request = new HttpRequestMessage(HttpMethod.Post, TradingEndpoint)
            {
                Content = new StringContent(xml, Encoding.UTF8, "text/xml")
            };
            request.Headers.Add("X-EBAY-API-SITEID", "0");
            request.Headers.Add("X-EBAY-API-COMPATIBILITY-LEVEL", "967");
            request.Headers.Add("X-EBAY-API-CALL-NAME", "GetUser");
            request.Headers.Add("X-EBAY-API-APP-NAME",  c.EbayClientId);
            request.Headers.Add("X-EBAY-API-DEV-NAME",  c.EbayDevId);
            request.Headers.Add("X-EBAY-API-CERT-NAME", c.EbayClientSecret);
            request.Headers.Add("X-EBAY-API-IAF-TOKEN", token);

            var response = await client.SendAsync(request);
            if (!response.IsSuccessStatusCode) return 0;

            var xmlBody = await response.Content.ReadAsStringAsync();
            var doc = XDocument.Parse(xmlBody);
            var feedbackScoreStr = doc.Root?.Element(EbayNs + "User")?.Element(EbayNs + "FeedbackScore")?.Value;
            return int.TryParse(feedbackScoreStr, out var score) ? score : 0;
        }
        catch
        {
            return 0;
        }
    }

    public async Task ProactiveTokenRefreshAsync()
    {
        var refreshToken = creds.GetRefreshToken();
        if (string.IsNullOrWhiteSpace(refreshToken)) return;
        await RefreshAccessTokenAsync(refreshToken);
    }

    /// <summary>
    /// The background top-up. Reports what happened instead of throwing, because its caller is a
    /// loop with nobody watching it — and a <c>catch { }</c> there is precisely how a connection
    /// that had been dead for a week could still be described as "not connected" and no more.
    /// </summary>
    public async Task<EbayRefreshProbeResult> TryProactiveRefreshAsync()
    {
        try
        {
            await ProactiveTokenRefreshAsync();
            return new EbayRefreshProbeResult(true, true, null, null);
        }
        catch (EbayTokenRefreshException ex)
        {
            log.Add(ex.InvalidGrant ? "Error" : "Warning",
                ex.InvalidGrant ? "eBay connection revoked" : "Scheduled eBay token refresh failed",
                ex.Message);
            return new EbayRefreshProbeResult(true, false, ex.StatusCode, ex.Message);
        }
        catch (Exception ex)
        {
            log.Add("Warning", "Scheduled eBay token refresh failed", Shorten(ex.Message));
            return new EbayRefreshProbeResult(true, false, null, Shorten(ex.Message));
        }
    }

    // ── Diagnostics probes ────────────────────────────────────────────────────
    // Both of these exist for ConnectionDoctor, and both answer rather than throw: a health check
    // that throws is exactly the silent failure it was written to replace. Neither returns a token
    // or a response body, so nothing secret can leak into a diagnostics payload.

    /// <summary>
    /// Runs the real refresh path (<see cref="ProactiveTokenRefreshAsync"/>) and reports what
    /// happened. <c>HttpStatus</c> is eBay's own status when eBay answered and refused; it is null
    /// when the call never got an answer at all (DNS, timeout, no credentials configured).
    /// </summary>
    public async Task<EbayRefreshProbeResult> ProbeTokenRefreshAsync()
    {
        if (string.IsNullOrWhiteSpace(creds.GetRefreshToken()))
            return new EbayRefreshProbeResult(Attempted: false, Succeeded: false, HttpStatus: null, Error: null);

        try
        {
            await ProactiveTokenRefreshAsync();
            return new EbayRefreshProbeResult(Attempted: true, Succeeded: true, HttpStatus: null, Error: null);
        }
        catch (EbayTokenRefreshException ex)
        {
            return new EbayRefreshProbeResult(true, false, ex.StatusCode, ex.Message);
        }
        catch (Exception ex)
        {
            return new EbayRefreshProbeResult(true, false, null, Shorten(ex.Message));
        }
    }

    /// <summary>
    /// The cheapest authenticated Sell API call there is — <c>getPrivileges</c> returns a few
    /// fields about the seller's own account, takes no parameters and costs no quota worth
    /// counting. Returns the HTTP status, or null when no response arrived.
    /// </summary>
    public async Task<(int? Status, string? Error)> ProbeSellApiAsync(CancellationToken ct = default)
    {
        var token = creds.GetUserToken();
        if (string.IsNullOrWhiteSpace(token)) return (null, "No stored eBay access token.");

        try
        {
            var client = httpClientFactory.CreateClient();
            client.Timeout = TimeSpan.FromSeconds(20);
            client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
            client.DefaultRequestHeaders.Add("X-EBAY-C-MARKETPLACE-ID", "EBAY_US");

            using var res = await client.GetAsync($"{BaseUrl}/sell/account/v1/privilege", ct);
            return ((int)res.StatusCode, null);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception ex)
        {
            return (null, ex.Message);
        }
    }

    /// <summary>
    /// The access token to call eBay with, renewed first if it is spent.
    /// </summary>
    /// <remarks>
    /// A missing access token is not the same as a missing connection: after a restart the access
    /// token may well be gone or hours stale while the 18-month refresh token sits in
    /// credentials.json, ready. This used to give up at "No eBay user token" without looking, which
    /// is a connected account reporting itself disconnected until the seller signed in again for
    /// no reason.
    /// </remarks>
    private async Task<string> GetOrRefreshTokenAsync()
    {
        var token = creds.GetUserToken();
        var refreshToken = creds.GetRefreshToken();

        if (string.IsNullOrWhiteSpace(token) && string.IsNullOrWhiteSpace(refreshToken))
            throw new InvalidOperationException(creds.Get().EbayReauthRequiredAt is not null
                ? creds.Get().EbayReauthReason
                : "This app isn't connected to eBay yet. Open Settings → eBay and click Connect eBay Account.");

        if (!creds.IsAccessTokenExpired()) return token;

        if (string.IsNullOrWhiteSpace(refreshToken))
        {
            log.Add("Warning", "Access token expired, no refresh token", "A fresh eBay sign-in is the only way back.");
            throw new InvalidOperationException(
                "The stored eBay access token has expired and there is no refresh token to renew it with. " +
                "Open Settings → eBay and click Connect eBay Account to sign in again.");
        }

        log.Add("Info", "Access token expired — refreshing", "Using stored refresh token");
        return await RefreshAccessTokenAsync(refreshToken);
    }

    // ── Import listings (Trading API + Inventory API merged) ─────────────────

    public async Task<List<EbayListingSummary>> GetListingsAsync()
    {
        var c = creds.Get();
        var env = c.EbaySandbox ? "Sandbox" : "Production";
        log.Add("Info", "Import listings started",
            $"Environment: {env}; Base URL: {BaseUrl}; Token expired: {creds.IsAccessTokenExpired()}; Refresh available: {!string.IsNullOrWhiteSpace(creds.GetRefreshToken())}");

        var token = await GetOrRefreshTokenAsync();

        // Trading API — returns ALL listings including those created on the eBay website
        var tradingListings = new List<EbayListingSummary>();
        try
        {
            tradingListings = await GetTradingApiListingsAsync(token);
        }
        catch (Exception ex)
        {
            log.Add("Warning", "Trading API failed", ex.Message);
        }

        // Inventory API — returns only API-created listings but with richer structured data
        var inventoryListings = new List<EbayListingSummary>();
        try
        {
            inventoryListings = await GetInventoryApiListingsAsync(token);
        }
        catch (Exception ex)
        {
            log.Add("Warning", "Inventory API failed (non-fatal)", ex.Message);
        }

        // Merge: Trading API is the base (has all listings); the Inventory API's richer structured
        // product data wins where both describe the same listing.
        //
        // Field-level, not whole-object. The Inventory API has no concept of a watch count, a view
        // item URL, a category name or a start time, so replacing the Trading entry outright used
        // to blank all four on every API-created listing. Those are exactly the fields the
        // inventory-health scan runs on, so the Trading values are carried across explicitly.
        var merged = new Dictionary<string, EbayListingSummary>(StringComparer.OrdinalIgnoreCase);
        foreach (var l in tradingListings)
            if (!string.IsNullOrEmpty(l.ListingId)) merged[l.ListingId] = l;
        foreach (var l in inventoryListings)
        {
            if (string.IsNullOrEmpty(l.ListingId)) continue;
            if (merged.TryGetValue(l.ListingId, out var fromTrading))
            {
                l.WatchCount   = fromTrading.WatchCount;
                l.ListingUrl   = fromTrading.ListingUrl;
                l.StartTimeUtc = fromTrading.StartTimeUtc;
                l.QuantitySold = fromTrading.QuantitySold;
                l.HitCount     = fromTrading.HitCount;
                l.ShippingCost = fromTrading.ShippingCost;
                l.ShippingCostKnown = fromTrading.ShippingCostKnown;
                if (string.IsNullOrWhiteSpace(l.Category)) l.Category = fromTrading.Category;
            }
            merged[l.ListingId] = l;
        }

        var result = merged.Values.OrderByDescending(l => l.WatchCount).ThenBy(l => l.Title).ToList();
        log.Add("Info", $"Import complete: {result.Count} listing(s)",
            $"Trading API: {tradingListings.Count}, Inventory API: {inventoryListings.Count}");

        return result;
    }

    // ── Trading API (GetMyeBaySelling) ────────────────────────────────────────

    private async Task<List<EbayListingSummary>> GetTradingApiListingsAsync(string token)
    {
        var c = creds.Get();
        log.Add("Info", "Calling eBay Trading API (GetMyeBaySelling)", TradingEndpoint);

        var results = new List<EbayListingSummary>();
        int pageNumber = 1;

        while (true)
        {
            var requestXml =
                $"""
                <?xml version="1.0" encoding="utf-8"?>
                <GetMyeBaySellingRequest xmlns="urn:ebay:apis:eBLBaseComponents">
                  <ActiveList>
                    <Include>true</Include>
                    <Pagination>
                      <EntriesPerPage>200</EntriesPerPage>
                      <PageNumber>{pageNumber}</PageNumber>
                    </Pagination>
                  </ActiveList>
                </GetMyeBaySellingRequest>
                """;

            var client = httpClientFactory.CreateClient();
            var request = new HttpRequestMessage(HttpMethod.Post, TradingEndpoint)
            {
                Content = new StringContent(requestXml, Encoding.UTF8, "text/xml")
            };
            request.Headers.Add("X-EBAY-API-SITEID", "0");
            request.Headers.Add("X-EBAY-API-COMPATIBILITY-LEVEL", "967");
            request.Headers.Add("X-EBAY-API-CALL-NAME", "GetMyeBaySelling");
            request.Headers.Add("X-EBAY-API-APP-NAME",  c.EbayClientId);
            request.Headers.Add("X-EBAY-API-DEV-NAME",  c.EbayDevId);
            request.Headers.Add("X-EBAY-API-CERT-NAME", c.EbayClientSecret);
            request.Headers.Add("X-EBAY-API-IAF-TOKEN", token);

            var response  = await client.SendAsync(request);
            var xmlBody   = await response.Content.ReadAsStringAsync();

            log.Add(response.IsSuccessStatusCode ? "Info" : "Warning",
                $"Trading API HTTP {(int)response.StatusCode} (page {pageNumber})",
                response.IsSuccessStatusCode
                    ? $"Response length: {xmlBody.Length} chars"
                    : xmlBody[..Math.Min(400, xmlBody.Length)]);

            if (!response.IsSuccessStatusCode)
                throw new Exception($"Trading API HTTP {(int)response.StatusCode}: {xmlBody[..Math.Min(500, xmlBody.Length)]}");

            var doc  = XDocument.Parse(xmlBody);
            var root = doc.Root;
            if (root == null) break;

            var ack = root.Element(EbayNs + "Ack")?.Value ?? "";
            if (ack is "Failure" or "PartialFailure")
            {
                var errors = root.Descendants(EbayNs + "Errors")
                    .Where(e => (e.Element(EbayNs + "SeverityCode")?.Value ?? "") == "Error")
                    .Select(e => $"[{e.Element(EbayNs + "ErrorCode")?.Value}] {e.Element(EbayNs + "ShortMessage")?.Value}: {e.Element(EbayNs + "LongMessage")?.Value}")
                    .ToList();
                var msg = string.Join("; ", errors);
                log.Add("Warning", $"Trading API Ack={ack}", msg);
                if (ack == "Failure") throw new Exception($"Trading API Failure: {msg}");
                // PartialFailure: log but continue
            }

            var itemArray = root.Descendants(EbayNs + "ItemArray").FirstOrDefault();
            var items = itemArray?.Elements(EbayNs + "Item").ToList() ?? [];
            log.Add("Info", $"Trading API page {pageNumber}: {items.Count} item(s)", $"Ack: {ack}");

            foreach (var item in items)
            {
                var itemId  = Xstr(item, "ItemID");
                var title   = Xstr(item, "Title");
                var sku     = Xstr(item, "SKU");

                decimal price = 0;
                var priceEl = item.Descendants(EbayNs + "CurrentPrice").FirstOrDefault();
                if (priceEl != null)
                    decimal.TryParse(priceEl.Value, System.Globalization.NumberStyles.Any, System.Globalization.CultureInfo.InvariantCulture, out price);

                int qty = 0;
                var qtyAvailEl = item.Descendants(EbayNs + "QuantityAvailable").FirstOrDefault();
                if (qtyAvailEl != null) int.TryParse(qtyAvailEl.Value, out qty);
                else int.TryParse(Xstr(item, "Quantity"), out qty);

                var thumbnail   = item.Descendants(EbayNs + "GalleryURL").FirstOrDefault()?.Value   ?? "";
                var listingUrl  = item.Descendants(EbayNs + "ViewItemURL").FirstOrDefault()?.Value  ?? "";
                var listingStatus = item.Descendants(EbayNs + "ListingStatus").FirstOrDefault()?.Value ?? "Active";
                var condition   = item.Descendants(EbayNs + "ConditionDisplayName").FirstOrDefault()?.Value ?? "";

                var primaryCat = item.Element(EbayNs + "PrimaryCategory");
                var categoryId = primaryCat?.Element(EbayNs + "CategoryID")?.Value   ?? "";
                var category   = primaryCat?.Element(EbayNs + "CategoryName")?.Value ?? "";

                int watchCount = 0;
                int.TryParse(Xstr(item, "WatchCount"), out watchCount);

                // How long it has been sitting, and what it did while it sat. GetMyeBaySelling
                // always returns StartTime; HitCount is only present on some accounts/call
                // versions, so it is read opportunistically and never depended on.
                DateTime? startTimeUtc = null;
                var startTimeText = item.Descendants(EbayNs + "StartTime").FirstOrDefault()?.Value;
                if (DateTime.TryParse(startTimeText, System.Globalization.CultureInfo.InvariantCulture,
                        System.Globalization.DateTimeStyles.AdjustToUniversal | System.Globalization.DateTimeStyles.AssumeUniversal,
                        out var parsedStart))
                    startTimeUtc = parsedStart;

                int quantitySold = 0;
                int.TryParse(item.Descendants(EbayNs + "QuantitySold").FirstOrDefault()?.Value, out quantitySold);

                int hitCount = 0;
                int.TryParse(item.Descendants(EbayNs + "HitCount").FirstOrDefault()?.Value, out hitCount);

                // What the buyer pays for shipping. Read opportunistically for the same reason as
                // HitCount: GetMyeBaySelling returns ShippingCostSummary on most listings and
                // nothing at all on some (calculated shipping with no ship-to address, freight,
                // local pickup). Whether it was stated is carried separately — Price Position ranks
                // on delivered price, and a missing block treated as $0 would put a freight item at
                // the front of the shelf.
                decimal shippingCost = 0m;
                var shippingKnown = false;
                var shippingEl = item.Descendants(EbayNs + "ShippingServiceCost").FirstOrDefault();
                if (shippingEl is not null)
                    shippingKnown = decimal.TryParse(shippingEl.Value,
                        System.Globalization.NumberStyles.Any,
                        System.Globalization.CultureInfo.InvariantCulture, out shippingCost);

                var lastModified = item.Descendants(EbayNs + "TimeLeft").FirstOrDefault()?.Value ?? "";

                results.Add(new EbayListingSummary
                {
                    ListingId    = itemId,
                    OfferId      = "",
                    Sku          = sku,
                    Title        = title,
                    Status       = listingStatus.ToUpperInvariant(),
                    Price        = price,
                    Quantity     = qty,
                    CategoryId   = categoryId,
                    Category     = category,
                    Condition    = condition,
                    ThumbnailUrl = thumbnail,
                    WatchCount   = watchCount,
                    ListingUrl   = listingUrl,
                    StartTimeUtc = startTimeUtc,
                    QuantitySold = quantitySold,
                    HitCount     = hitCount,
                    ShippingCost = shippingKnown ? shippingCost : 0m,
                    ShippingCostKnown = shippingKnown,
                    LastUpdated  = "",
                    Data         = new PostListingRequest
                    {
                        Title       = title,
                        CategoryId  = categoryId,
                        Category    = category,
                        Price       = price,
                        Quantity    = qty,
                        Condition   = condition,
                        ImageUrls   = string.IsNullOrEmpty(thumbnail) ? [] : [thumbnail],
                    }
                });
            }

            // Pagination
            var paginationResult = root.Descendants(EbayNs + "PaginationResult").FirstOrDefault();
            var totalPages = 1;
            int.TryParse(paginationResult?.Element(EbayNs + "TotalNumberOfPages")?.Value, out totalPages);

            if (items.Count == 0 || pageNumber >= totalPages || pageNumber >= 50) break;
            pageNumber++;
        }

        log.Add("Info", $"Trading API: {results.Count} active listing(s) across {pageNumber} page(s)", "");
        return results;
    }

    // ── Inventory API listings ────────────────────────────────────────────────

    private async Task<List<EbayListingSummary>> GetInventoryApiListingsAsync(string token)
    {
        var client = httpClientFactory.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        client.DefaultRequestHeaders.Add("X-EBAY-C-MARKETPLACE-ID", "EBAY_US");

        List<JsonElement> rawOffers;
        try
        {
            rawOffers = await GetPagedArrayAsync(client, "/sell/inventory/v1/offer", "offers", 100);
        }
        catch (Exception ex)
        {
            if (ex.Message.Contains("400") && ex.Message.Contains("25707"))
            {
                log.Add("Info", "Inventory API: no API-created offers (HTTP 400/25707)",
                    "Listings created on the eBay website are not visible to the Inventory API.");
                return [];
            }
            throw;
        }

        var statusGroups = rawOffers.Count == 0
            ? "No offers"
            : string.Join("; ", rawOffers
                .GroupBy(o =>
                {
                    var s  = Str(o, "status");
                    var ls = o.TryGetProperty("listing", out var lst) ? Str(lst, "listingStatus") : "(no listing)";
                    return $"{s}/{ls}";
                })
                .Select(g => $"{g.Key}:{g.Count()}"));
        log.Add("Info", $"Inventory API: {rawOffers.Count} raw offer(s)", statusGroups);

        var offers = rawOffers.Where(IsActivePublishedOffer).ToList();
        log.Add("Info", $"Inventory API: {offers.Count} PUBLISHED+ACTIVE offer(s)", $"Dropped {rawOffers.Count - offers.Count}");

        var itemsBySku = new Dictionary<string, JsonElement>();
        try
        {
            foreach (var item in await GetPagedArrayAsync(client, "/sell/inventory/v1/inventory_item", "inventoryItems", 200))
            {
                if (item.TryGetProperty("sku", out var s))
                    itemsBySku[s.GetString()!] = item;
            }
        }
        catch (Exception ex)
        {
            log.Add("Warning", "Inventory items API failed (non-fatal)", ex.Message);
        }

        var listings = new List<EbayListingSummary>();
        foreach (var offer in offers)
        {
            var sku        = Str(offer, "sku");
            var offerId    = Str(offer, "offerId");
            var categoryId = Str(offer, "categoryId");
            var format     = offer.TryGetProperty("format", out var fmt) ? fmt.GetString() ?? "FIXED_PRICE" : "FIXED_PRICE";
            var listingId  = offer.TryGetProperty("listing", out var lst) && lst.TryGetProperty("listingId", out var lid) ? lid.GetString() ?? "" : "";
            var offerStatus   = Str(offer, "status");
            var listingStatus = offer.TryGetProperty("listing", out var listing) ? Str(listing, "listingStatus") : "";
            var status     = string.IsNullOrWhiteSpace(listingStatus) ? offerStatus : listingStatus;

            decimal price = 0;
            if (offer.TryGetProperty("pricingSummary", out var ps) && ps.TryGetProperty("price", out var pv) && pv.TryGetProperty("value", out var pval))
                decimal.TryParse(pval.GetString(), System.Globalization.NumberStyles.Any, System.Globalization.CultureInfo.InvariantCulture, out price);

            int qty = offer.TryGetProperty("availableQuantity", out var qp) ? qp.GetInt32() : 1;

            string title = "", brand = "", description = "", condition = "", conditionDesc = "", thumbnail = "";
            string mpn = "", upc = "", ean = "", isbn = "";
            var imageUrls = new List<string>();
            var specifics = new Dictionary<string, string>();

            if (itemsBySku.TryGetValue(sku, out var inv))
            {
                condition     = Str(inv, "condition");
                conditionDesc = inv.TryGetProperty("conditionDescription", out var cd) ? cd.GetString() ?? "" : "";
                if (inv.TryGetProperty("product", out var prod))
                {
                    title       = Str(prod, "title");
                    brand       = Str(prod, "brand");
                    description = Str(prod, "description");
                    mpn         = Str(prod, "mpn");
                    if (prod.TryGetProperty("upc",  out var u)) upc  = u.EnumerateArray().FirstOrDefault().GetString() ?? "";
                    if (prod.TryGetProperty("ean",  out var e)) ean  = e.EnumerateArray().FirstOrDefault().GetString() ?? "";
                    if (prod.TryGetProperty("isbn", out var i)) isbn = i.EnumerateArray().FirstOrDefault().GetString() ?? "";
                    if (prod.TryGetProperty("imageUrls", out var imgs))
                        foreach (var img in imgs.EnumerateArray()) imageUrls.Add(img.GetString() ?? "");
                    if (prod.TryGetProperty("aspects", out var asp))
                        foreach (var a in asp.EnumerateObject())
                            specifics[a.Name] = a.Value.EnumerateArray().FirstOrDefault().GetString() ?? "";
                }
            }

            thumbnail = imageUrls.FirstOrDefault() ?? "";

            listings.Add(new EbayListingSummary
            {
                OfferId      = offerId,
                ListingId    = listingId,
                Sku          = sku,
                Status       = status,
                Title        = title,
                CategoryId   = categoryId,
                LastUpdated  = Str(offer, "lastModifiedDate"),
                Price        = price,
                Quantity     = qty,
                Condition    = condition,
                ThumbnailUrl = thumbnail,
                Data = new PostListingRequest
                {
                    Title                = title,
                    CategoryId           = categoryId,
                    Condition            = condition,
                    ConditionDescription = conditionDesc,
                    Brand                = brand,
                    Mpn                  = mpn,
                    Upc                  = upc,
                    Ean                  = ean,
                    Isbn                 = isbn,
                    Description          = description,
                    Price                = price,
                    Quantity             = qty,
                    ListingFormat        = format,
                    ImageUrls            = imageUrls,
                    ItemSpecifics        = specifics,
                }
            });
        }

        return listings;
    }

    // ── Business Policies (Account API) ──────────────────────────────────────

    public async Task<BusinessPoliciesResult> GetBusinessPoliciesAsync()
    {
        var token = await GetOrRefreshTokenAsync();
        var client = httpClientFactory.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        client.DefaultRequestHeaders.Add("X-EBAY-C-MARKETPLACE-ID", "EBAY_US");

        var fulfillment = await FetchPoliciesAsync(client, "fulfillment_policy",  "fulfillmentPolicies", "fulfillmentPolicyId");
        var payment     = await FetchPoliciesAsync(client, "payment_policy",      "paymentPolicies",     "paymentPolicyId");
        var returnPol   = await FetchPoliciesAsync(client, "return_policy",       "returnPolicies",      "returnPolicyId");

        log.Add("Info", "Business policies loaded",
            $"Fulfillment: {fulfillment.Policies.Count}, Payment: {payment.Policies.Count}, Return: {returnPol.Policies.Count}");

        var errors = new[] { fulfillment.Error, payment.Error, returnPol.Error }
            .Where(e => !string.IsNullOrEmpty(e)).ToList();

        return new BusinessPoliciesResult(
            fulfillment.Policies, payment.Policies, returnPol.Policies,
            errors.Count > 0 ? string.Join("; ", errors) : null);
    }

    /// <summary>
    /// Renames one business policy, changing nothing else about it.
    /// </summary>
    /// <param name="kind">
    /// <c>fulfillment_policy</c>, <c>payment_policy</c> or <c>return_policy</c>.
    /// </param>
    /// <remarks>
    /// eBay's PUT replaces the whole policy, so sending only a name would blank every shipping
    /// service, cost and handling time on it. This reads the policy back first and edits the one
    /// field, so a rename cannot quietly destroy a seller's shipping setup — the failure mode that
    /// matters here is not "the rename failed", it is "the rename worked and took the rates with it".
    /// </remarks>
    public async Task<string?> RenamePolicyAsync(string kind, string policyId, string newName)
    {
        if (kind is not ("fulfillment_policy" or "payment_policy" or "return_policy"))
            return $"Unknown policy type '{kind}'.";
        if (string.IsNullOrWhiteSpace(policyId)) return "No policy id.";
        if (string.IsNullOrWhiteSpace(newName))  return "No new name.";

        var token = await GetOrRefreshTokenAsync();
        var client = httpClientFactory.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        client.DefaultRequestHeaders.Add("X-EBAY-C-MARKETPLACE-ID", "EBAY_US");

        var url = $"{BaseUrl}/sell/account/v1/{kind}/{policyId}";

        var getRes = await client.GetAsync(url);
        var current = await getRes.Content.ReadAsStringAsync();
        if (!getRes.IsSuccessStatusCode)
            return $"Could not read policy {policyId}: HTTP {(int)getRes.StatusCode} {current[..Math.Min(200, current.Length)]}";

        // Rebuild the object with the name swapped and every other property copied verbatim.
        using var doc = JsonDocument.Parse(current);
        var buffer = new MemoryStream();
        using (var w = new Utf8JsonWriter(buffer))
        {
            w.WriteStartObject();
            foreach (var prop in doc.RootElement.EnumerateObject())
            {
                if (prop.NameEquals("name")) continue;   // replaced below
                prop.WriteTo(w);
            }
            w.WriteString("name", newName);
            w.WriteEndObject();
        }

        var payload = new StringContent(
            System.Text.Encoding.UTF8.GetString(buffer.ToArray()),
            System.Text.Encoding.UTF8, "application/json");

        var putRes = await client.PutAsync(url, payload);
        var putBody = await putRes.Content.ReadAsStringAsync();

        if (!putRes.IsSuccessStatusCode)
        {
            log.Add("Warning", "Policy rename failed",
                $"{kind} {policyId}: HTTP {(int)putRes.StatusCode} {putBody[..Math.Min(300, putBody.Length)]}");
            return $"HTTP {(int)putRes.StatusCode}: {putBody[..Math.Min(200, putBody.Length)]}";
        }

        log.Add("Info", "Policy renamed", $"{kind} {policyId} is now \"{newName}\".");
        return null;
    }

    private async Task<(List<PolicyInfo> Policies, string? Error)> FetchPoliciesAsync(
        HttpClient client, string endpoint, string arrayName, string idField)
    {
        var c = creds.Get();
        var url = $"{BaseUrl}/sell/account/v1/{endpoint}?marketplace_id=EBAY_US";
        try
        {
            var res  = await client.GetAsync(url);
            var body = await res.Content.ReadAsStringAsync();

            log.Add(res.IsSuccessStatusCode ? "Info" : "Warning",
                $"Policy fetch {endpoint} HTTP {(int)res.StatusCode}",
                res.IsSuccessStatusCode
                    ? $"{arrayName} body length: {body.Length}"
                    : body[..Math.Min(400, body.Length)]);

            if (!res.IsSuccessStatusCode)
                return ([], $"{endpoint} HTTP {(int)res.StatusCode}: {body[..Math.Min(200, body.Length)]}");

            using var doc = JsonDocument.Parse(body);
            var list = new List<PolicyInfo>();
            if (doc.RootElement.TryGetProperty(arrayName, out var arr))
            {
                foreach (var item in arr.EnumerateArray())
                {
                    var id   = Str(item, idField);
                    var name = Str(item, "name");
                    var isDefault = item.TryGetProperty("categoryTypes", out var cts)
                        && cts.ValueKind == JsonValueKind.Array
                        && cts.EnumerateArray().Any(ct => ct.TryGetProperty("default", out var d) && d.ValueKind == JsonValueKind.True);
                    if (!string.IsNullOrEmpty(id))
                        list.Add(new PolicyInfo(id, name, isDefault));
                }
            }
            return (list, null);
        }
        catch (Exception ex)
        {
            log.Add("Warning", $"Policy fetch {endpoint} exception", ex.Message);
            return ([], ex.Message);
        }
    }

    // ── Create / update listings ──────────────────────────────────────────────

    /// <summary>
    /// Picks the policy to use when the seller has not chosen one: eBay's own default if it marks one,
    /// otherwise the only policy, otherwise the first. Null when the account has none at all.
    /// Pure and static so the choice can be tested without eBay.
    /// </summary>
    public static string? PickDefaultPolicyId(IReadOnlyList<PolicyInfo> policies)
    {
        if (policies.Count == 0) return null;
        return (policies.FirstOrDefault(p => p.IsDefault) ?? policies[0]).Id;
    }

    /// <summary>
    /// Fills any blank shipping / payment / returns policy from the seller's own eBay account, then
    /// remembers the choice so it is a one-time step. A seller who has set policies, or picked one for
    /// this listing, is never overridden. If the account has no policy of a kind, the request is left
    /// as it was and the existing 'policies not configured' message still explains it.
    /// </summary>
    private async Task EnsurePolicyIdsAsync(PostListingRequest req)
    {
        var c = creds.Get();
        bool NeedF() => string.IsNullOrWhiteSpace(req.FulfillmentPolicyId) && string.IsNullOrWhiteSpace(c.EbayFulfillmentPolicyId);
        bool NeedP() => string.IsNullOrWhiteSpace(req.PaymentPolicyId)     && string.IsNullOrWhiteSpace(c.EbayPaymentPolicyId);
        bool NeedR() => string.IsNullOrWhiteSpace(req.ReturnPolicyId)      && string.IsNullOrWhiteSpace(c.EbayReturnPolicyId);
        if (!NeedF() && !NeedP() && !NeedR()) return;

        try
        {
            var found = await GetBusinessPoliciesAsync();
            var patch = new CredentialsPatch();
            var chosen = new List<string>();

            if (NeedF() && PickDefaultPolicyId(found.FulfillmentPolicies) is { } f) { req.FulfillmentPolicyId = f; patch.EbayFulfillmentPolicyId = f; chosen.Add("shipping"); }
            if (NeedP() && PickDefaultPolicyId(found.PaymentPolicies)     is { } p) { req.PaymentPolicyId     = p; patch.EbayPaymentPolicyId     = p; chosen.Add("payment"); }
            if (NeedR() && PickDefaultPolicyId(found.ReturnPolicies)      is { } r) { req.ReturnPolicyId      = r; patch.EbayReturnPolicyId      = r; chosen.Add("returns"); }

            // The account has none of a kind: opt in to policy management and create a sensible default.
            if (NeedF() && string.IsNullOrWhiteSpace(req.FulfillmentPolicyId) || NeedP() && string.IsNullOrWhiteSpace(req.PaymentPolicyId) || NeedR() && string.IsNullOrWhiteSpace(req.ReturnPolicyId))
            {
                await OptInToPolicyManagementAsync();
                if (string.IsNullOrWhiteSpace(req.FulfillmentPolicyId) && NeedF() && await CreateDefaultPolicyAsync("fulfillment_policy", "fulfillmentPolicyId") is { } nf) { req.FulfillmentPolicyId = nf; patch.EbayFulfillmentPolicyId = nf; chosen.Add("shipping (created)"); }
                if (string.IsNullOrWhiteSpace(req.PaymentPolicyId)     && NeedP() && await CreateDefaultPolicyAsync("payment_policy", "paymentPolicyId")         is { } np) { req.PaymentPolicyId = np; patch.EbayPaymentPolicyId = np; chosen.Add("payment (created)"); }
                if (string.IsNullOrWhiteSpace(req.ReturnPolicyId)      && NeedR() && await CreateDefaultPolicyAsync("return_policy", "returnPolicyId")           is { } nr) { req.ReturnPolicyId = nr; patch.EbayReturnPolicyId = nr; chosen.Add("returns (created)"); }
            }

            if (chosen.Count > 0)
            {
                creds.Save(patch);
                log.Add("Info", "Business policies chosen automatically",
                    $"No saved policy for: {string.Join(", ", chosen)}. Used the account default and saved it.");
            }
        }
        catch (Exception ex)
        {
            // Never turn a lookup hiccup into a different failure: fall through to the normal check.
            log.Add("Warning", "Could not look up business policies automatically", ex.Message);
        }
    }

    private async Task OptInToPolicyManagementAsync()
    {
        try
        {
            var client = httpClientFactory.CreateClient();
            client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", await GetOrRefreshTokenAsync());
            var res = await client.PostAsync($"{BaseUrl}/sell/account/v1/program/opt_in",
                new StringContent("{\"programType\":\"SELLING_POLICY_MANAGEMENT\"}", System.Text.Encoding.UTF8, "application/json"));
            log.Add("Info", "Policy management opt-in", $"HTTP {(int)res.StatusCode}");
        }
        catch (Exception ex) { log.Add("Warning", "Policy management opt-in failed", ex.Message); }
    }

    /// <summary>Creates a plain default policy (free USPS Priority, 30-day returns, immediate pay) and returns its id.</summary>
    /// <summary>Creates one default policy on request ("fulfillment", "payment" or "return") and returns its id.</summary>
    public async Task<string?> CreateDefaultPolicyForKindAsync(string kind)
    {
        await OptInToPolicyManagementAsync();
        return kind switch
        {
            "fulfillment" => await CreateDefaultPolicyAsync("fulfillment_policy", "fulfillmentPolicyId"),
            "payment"     => await CreateDefaultPolicyAsync("payment_policy", "paymentPolicyId"),
            "return"      => await CreateDefaultPolicyAsync("return_policy", "returnPolicyId"),
            _             => null,
        };
    }

    private async Task<string?> CreateDefaultPolicyAsync(string kind, string idField)
    {
        try
        {
            var client = httpClientFactory.CreateClient();
            client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", await GetOrRefreshTokenAsync());
            client.DefaultRequestHeaders.Add("X-EBAY-C-MARKETPLACE-ID", "EBAY_US");
            const string cat = "\"categoryTypes\":[{\"name\":\"ALL_EXCLUDING_MOTORS_VEHICLES\"}],\"marketplaceId\":\"EBAY_US\"";
            var body = kind switch
            {
                "payment_policy" => "{\"name\":\"ING default payment\"," + cat + ",\"immediatePay\":true}",
                "return_policy" => "{\"name\":\"ING default returns\"," + cat + ",\"returnsAccepted\":true,\"returnPeriod\":{\"value\":30,\"unit\":\"DAY\"},\"refundMethod\":\"MONEY_BACK\",\"returnShippingCostPayer\":\"BUYER\"}",
                _ => "{\"name\":\"ING default shipping\"," + cat + ",\"handlingTime\":{\"value\":1,\"unit\":\"DAY\"},\"shippingOptions\":[{\"optionType\":\"DOMESTIC\",\"costType\":\"FLAT_RATE\",\"shippingServices\":[{\"sortOrder\":1,\"shippingCarrierCode\":\"USPS\",\"shippingServiceCode\":\"USPSPriority\",\"freeShipping\":true}]}]}",
            };
            var res = await client.PostAsync($"{BaseUrl}/sell/account/v1/{kind}", new StringContent(body, System.Text.Encoding.UTF8, "application/json"));
            var txt = await res.Content.ReadAsStringAsync();
            if (!res.IsSuccessStatusCode)
            {
                log.Add("Warning", $"Could not create default {kind}", $"HTTP {(int)res.StatusCode} {txt[..Math.Min(300, txt.Length)]}");
                return null;
            }
            using var doc = JsonDocument.Parse(txt);
            var id = doc.RootElement.TryGetProperty(idField, out var v) ? v.GetString() : null;
            log.Add("Info", $"Created default {kind}", id ?? "(no id)");
            return id;
        }
        catch (Exception ex) { log.Add("Warning", $"Could not create default {kind}", ex.Message); return null; }
    }

    public async Task<string> CreateListingAsync(PostListingRequest req, string? userToken)
    {
        await EnsurePolicyIdsAsync(req);
        var token = !string.IsNullOrWhiteSpace(userToken) ? userToken : await GetOrRefreshTokenAsync();
        var client = httpClientFactory.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);

        // The seller's own SKU when the draft carries one. This path addresses every call to the
        // SKU, so it cannot be blank — but it can be theirs, and it is what joins the listing back
        // to what the item cost.
        var sku = SellerSku.For(req.Sku);
        await CreateInventoryItemAsync(client, req, sku);
        return await CreateOfferAsync(client, req, sku);
    }

    public async Task<PublishListingResult> PublishListingAsync(PostListingRequest req)
    {
        await EnsurePolicyIdsAsync(req);
        var token = await GetOrRefreshTokenAsync();
        // Not minted. A listing published without a SKU is published without one — the seller's
        // Seller Hub is theirs, and a random code in it is a key they cannot look anything up by.
        var sku = SellerSku.Sanitize(req.Sku);
        var listingId = await AddFixedPriceItemAsync(token, req, sku);
        log.Add("Info", "eBay listing published live (Trading API)",
            $"Listing ID: {listingId}{(sku.Length > 0 ? $"; SKU: {sku}" : "")}");
        return new PublishListingResult("", listingId, sku);
    }

    // ── Trading API: AddFixedPriceItem ────────────────────────────────────────

    private static string TradingPackageType(string inventoryApiType) => inventoryApiType switch
    {
        "LETTER"                       => "Letter",
        "LARGE_ENVELOPE_OR_FLAT_PACK"  => "LargeEnvelope",
        "PACKAGE_THICK_ENVELOPE"       => "PackageThickEnvelope",
        "MAILING_BOX"                  => "Mailing",
        "BULKY_GOODS"                  => "BulkyGoods",
        "VERY_LARGE_PACKAGE"           => "BulkyGoods",
        _                              => "PackageThickEnvelope"
    };

    // eBay condition IDs 4000 / 5000 / 6000 ("Very Good" / "Good" / "Acceptable") exist ONLY in the
    // media categories — Books, Movies & TV, Music, Video Games. Every other category, Business &
    // Industrial included, refuses them with "The provided condition id is invalid for the selected
    // primary category id" — which is exactly what bounced a Fanuc servo amplifier the AI graded
    // USED_GOOD. Outside media, every used grade collapses to plain Used (3000); the grade the AI
    // saw still reaches the buyer through ConditionDescription, so nothing is lost but the rejection.
    // 2000 (Certified Refurbished) and 2750 (Like New) are eligibility- and category-gated and get
    // refused just as widely, so "like new" is the universally-safe 3000 too.
    private static int ConditionId(string condition, bool mediaCategory) => condition switch
    {
        "NEW"                       => 1000,
        "FOR_PARTS_OR_NOT_WORKING"  => 7000,
        "USED_VERY_GOOD"            => mediaCategory ? 4000 : 3000,
        "USED_GOOD"                 => mediaCategory ? 5000 : 3000,
        "USED_ACCEPTABLE"           => mediaCategory ? 6000 : 3000,
        _                           => 3000,   // LIKE_NEW, USED_EXCELLENT, and anything unmapped
    };

    // Whether a category uses the graded media conditions (4000/5000/6000). The reliable signal
    // without a second eBay metadata round trip is the category's NAME: media leaf categories are
    // named for what they hold. Conservative on purpose — an unrecognised name is treated as
    // non-media, so the safe 3000 is the default and only a clear media category opts into the
    // graded IDs. "video game"/"console" rather than a bare "game" so Toys' Board Games do not match.
    private static readonly System.Text.RegularExpressions.Regex MediaCategoryName = new(
        @"\b(books?|magazines?|textbooks?|dvds?|blu-?rays?|movies?|films?|music|cds?|vinyl|records?|cassettes?|video ?games?|game consoles?)\b",
        System.Text.RegularExpressions.RegexOptions.IgnoreCase | System.Text.RegularExpressions.RegexOptions.Compiled);

    private static bool IsMediaCategory(string? categoryName) =>
        !string.IsNullOrWhiteSpace(categoryName) && MediaCategoryName.IsMatch(categoryName);

    private static string Xe(string? s) =>
        string.IsNullOrEmpty(s) ? "" : System.Security.SecurityElement.Escape(s)!;

    // Strip words and patterns that trigger eBay's "improper words" policy filter
    private static string CountryName(string code) => code.ToUpper() switch
    {
        "CN" => "China",
        "HK" => "Hong Kong",
        "GB" => "United Kingdom",
        "DE" => "Germany",
        "JP" => "Japan",
        "CA" => "Canada",
        "AU" => "Australia",
        _    => "United States",
    };

    private static string SanitizeTitle(string? title)
    {
        if (string.IsNullOrEmpty(title)) return "";
        return title
            .Replace("—", "-").Replace("–", "-")
            .Replace("'", "'").Replace("'", "'")
            .Replace(""", "\"").Replace(""", "\"")
            .Replace("…", "...").Replace("®", "").Replace("™", "").Replace("©", "")
            .Replace("�", "");
    }

    private static string SanitizeDescription(string? desc)
    {
        if (string.IsNullOrEmpty(desc)) return "";
        // Replace fancy Unicode punctuation with ASCII equivalents
        desc = desc
            .Replace("—", "-").Replace("–", "-")   // em/en dash
            .Replace("‘", "'").Replace("’", "'")   // smart single quotes
            .Replace("“", "\"").Replace("”", "\"") // smart double quotes
            .Replace("…", "...").Replace("®", "")  // ellipsis, registered TM
            .Replace("™", "").Replace("©", "")     // TM symbol, copyright
            .Replace("�", "");                          // replacement character
        // Remove external URLs — eBay flags href/src pointing off-eBay
        desc = System.Text.RegularExpressions.Regex.Replace(
            desc, @"(https?://|www\.)\S+", "", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
        // Remove href and src attributes entirely
        desc = System.Text.RegularExpressions.Regex.Replace(
            desc, @"\s*(href|src)\s*=\s*[""'][^""']*[""']", "", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
        // Replace flagged phrases
        var replacements = new (string Pattern, string With)[]
        {
            (@"\bguaranteed?\b",                        "assured"),
            (@"\bwarranty\b",                           "coverage"),
            (@"\bbest price\b",                         "great value"),
            (@"\blowest price\b",                       "competitive price"),
            (@"\bcheapest\b",                           "best value"),
            (@"\bclick here\b",                         "see details"),
            (@"\bcontact us\b",                         "contact seller"),
            (@"\bmessage (?:us|me|seller)\b",           "contact seller via eBay"),
            (@"[\-–]\s*verify before publishing[^<\n]*",""), // strip Claude's internal notes
            (@"\bverify before publishing\b[^<\n]*",    ""),
            (@"\[email[^\]]*\]",                        ""),
            (@"\b[\w.+-]+@[\w-]+\.\w+\b",               ""),  // email addresses
            (@"\b\d{3}[-.\s]\d{3}[-.\s]\d{4}\b",        ""),  // phone numbers
        };
        foreach (var (pattern, with) in replacements)
            desc = System.Text.RegularExpressions.Regex.Replace(
                desc, pattern, with, System.Text.RegularExpressions.RegexOptions.IgnoreCase);
        return desc;
    }

    private async Task<string> AddFixedPriceItemAsync(string token, PostListingRequest req, string sku)
    {
        var c = creds.Get();

        var fulfillmentId = !string.IsNullOrWhiteSpace(req.FulfillmentPolicyId) ? req.FulfillmentPolicyId : c.EbayFulfillmentPolicyId;
        var paymentId     = !string.IsNullOrWhiteSpace(req.PaymentPolicyId)     ? req.PaymentPolicyId     : c.EbayPaymentPolicyId;
        var returnId      = !string.IsNullOrWhiteSpace(req.ReturnPolicyId)      ? req.ReturnPolicyId      : c.EbayReturnPolicyId;

        var missing = new List<string>();
        if (string.IsNullOrWhiteSpace(fulfillmentId)) missing.Add("Fulfillment Policy ID");
        if (string.IsNullOrWhiteSpace(paymentId))     missing.Add("Payment Policy ID");
        if (string.IsNullOrWhiteSpace(returnId))      missing.Add("Return Policy ID");
        if (missing.Count > 0)
            throw new InvalidOperationException(
                $"eBay Seller Policies not configured: {string.Join(", ", missing)}. Open Settings → eBay Seller Policies.");

        var country  = string.IsNullOrWhiteSpace(req.ItemLocationCountry) ? "US" : req.ItemLocationCountry;
        var duration = req.ListingFormat == "AUCTION" ? $"Days_{req.DurationDays}" : "GTC";
        var condId   = ConditionId(req.Condition, IsMediaCategory(req.Category));

        // Validate category — if the AI gave us a malformed or unknown ID, fall back via suggestions
        var categoryId = (req.CategoryId ?? "").Replace(",", "").Trim();
        if (string.IsNullOrWhiteSpace(categoryId) || !categoryId.All(char.IsDigit))
        {
            var suggestions = await GetCategorySuggestionsAsync(req.Title ?? req.Category ?? "item");
            categoryId = suggestions.FirstOrDefault()?.Id ?? "99";
            log.Add("Info", "Category ID corrected via suggestion", $"'{req.CategoryId}' → '{categoryId}'");
        }

        // ── Category lookup table — keyword → verified eBay leaf category ID ────
        var titleLower = (req.Title ?? "").ToLowerInvariant();
        var catLower   = (req.Category ?? "").ToLowerInvariant();
        var combined   = titleLower + " " + catLower;

        // Mining hardware — ALL types belong in 179171 (Miners)
        var miningKeywords = new[]
        {
            // Complete miners
            "antminer", "whatsminer", "goldshell", "iceriver", "jasminer", "avalon", "canaan",
            "innosilicon", "bitmain", "microbt", "strongu", "ebang", "aladdin",
            // Model numbers
            "s19", "s21", "s17", "s15", "t19", "t21", "t17", "l7", "l9", "ka3", "ks0", "ks1",
            "ks2", "ks3", "ks5", "kd6", "kd9", "al3", "x16", "x4", "m20", "m30", "m50", "m60",
            // Components
            "hash board", "hashboard", "control board", "controller board", "hash rate board",
            "cb6", "cb7", "cb8", "a113", "a112", "a111", "bm1387", "bm1397", "bm1366", "bm1368",
            // PSUs
            "apw3", "apw7", "apw9", "apw12", "apw17", "p21", "p17", "c13", "server psu", "mining psu",
            "miner power supply", "1800w psu", "2200w psu", "2400w psu", "3200w psu",
            // Tools & accessories
            "test fixture", "miner repair", "hash board tester", "chip tester", "miner tool",
            "mining repair", "miner fan", "mining cable", "pcie cable", "mining frame",
            // General
            "asic", "bitcoin miner", "btc miner", "sha-256 miner", "scrypt miner",
            "crypto miner", "mining rig", "cryptocurrency miner", "miner",
        };

        // Vitamins & supplements — 180959
        var supplementKeywords = new[]
        {
            "vitamin", "supplement", "coq10", "omega-3", "omega 3", "fish oil", "probiotics",
            "magnesium", "zinc", "capsule", "softgel", "gummy vitamin", "multivitamin",
            "collagen", "protein powder", "pre-workout", "creatine", "whey protein"
        };

        // Electronics components — 64800 (Electronic Components & Semiconductors)
        var electronicsKeywords = new[]
        {
            "capacitor", "resistor", "transistor", "mosfet", "ic chip", "microcontroller",
            "arduino", "raspberry pi", "pcb board", "soldering", "oscilloscope"
        };

        var keywordOverrideApplied = false;

        if (miningKeywords.Any(k => combined.Contains(k)))
        {
            if (categoryId != "179171")
                log.Add("Info", "Category → 179171 (Miners)", $"Was: {categoryId}");
            categoryId = "179171";
            keywordOverrideApplied = true;
        }
        else if (supplementKeywords.Any(k => combined.Contains(k)))
        {
            if (categoryId != "180959")
                log.Add("Info", "Category → 180959 (Vitamins & Minerals)", $"Was: {categoryId}");
            categoryId = "180959";
            keywordOverrideApplied = true;
        }
        else if (electronicsKeywords.Any(k => combined.Contains(k)))
        {
            if (categoryId != "64800")
                log.Add("Info", "Category → 64800 (Electronic Components)", $"Was: {categoryId}");
            categoryId = "64800";
            keywordOverrideApplied = true;
        }

        // Taxonomy leaf-check — skip if we already applied a keyword override (those are known-good leaf categories)
        if (!keywordOverrideApplied)
        {
            try
            {
                var leafToken   = await GetOrRefreshTokenAsync();
                var leafClient  = httpClientFactory.CreateClient();
                var treeId      = _categoryTreeId ?? "0";
                var leafRequest = new HttpRequestMessage(HttpMethod.Get,
                    $"https://api.ebay.com/commerce/taxonomy/v1/category_tree/{treeId}/get_category_subtree?category_id={categoryId}");
                leafRequest.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", leafToken);
                var leafResp = await leafClient.SendAsync(leafRequest);
                if (leafResp.IsSuccessStatusCode)
                {
                    using var leafDoc = System.Text.Json.JsonDocument.Parse(await leafResp.Content.ReadAsStringAsync());
                    if (leafDoc.RootElement.TryGetProperty("categorySubtreeNode", out var subtreeNode))
                    {
                        var isLeaf = subtreeNode.TryGetProperty("leafCategoryTreeNode", out var lv) && lv.GetBoolean();
                        if (!isLeaf)
                        {
                            var suggestions = await GetCategorySuggestionsAsync(req.Title ?? "item");
                            var corrected   = suggestions.FirstOrDefault()?.Id ?? "179171";
                            log.Add("Warning", "Non-leaf category auto-corrected", $"{categoryId} → {corrected}");
                            categoryId = corrected;
                        }
                        else
                        {
                            log.Add("Info", "Category leaf-check passed", categoryId);
                        }
                    }
                }
            }
            catch { /* non-fatal — proceed with current categoryId */ }
        }
        else
        {
            log.Add("Info", "Category leaf-check skipped (keyword override)", categoryId);
        }

        var aspectsXml = req.ItemSpecifics.Count > 0
            ? "<ItemSpecifics>" + string.Join("", req.ItemSpecifics.Select(kv =>
                $"<NameValueList><Name>{Xe(kv.Key)}</Name><Value>{Xe(kv.Value)}</Value></NameValueList>")) + "</ItemSpecifics>"
            : "";

        var publicImageUrls = req.ImageUrls
            .Where(u => !string.IsNullOrEmpty(u) && u.StartsWith("http", StringComparison.OrdinalIgnoreCase))
            .Take(12).ToList();
        var pictureXml = publicImageUrls.Count > 0
            ? "<PictureDetails>" + string.Join("", publicImageUrls.Select(u =>
                $"<PictureURL>{Xe(u)}</PictureURL>")) + "</PictureDetails>"
            : "";

        var descCdata = $"<![CDATA[{SanitizeDescription(req.Description)}]]>";

        // ShippingPackageDetails omitted — covered by the seller's fulfillment policy

        var bestOfferXml = req.BestOfferEnabled
            ? $"""
              <BestOfferDetails>
                <BestOfferEnabled>true</BestOfferEnabled>
              </BestOfferDetails>
              """
            : "";
        // Automatic offer rules ride on ListingDetails in the Trading API.
        if (req.BestOfferEnabled && (req.AutoAcceptPrice.HasValue || req.AutoDeclinePrice.HasValue))
        {
            var inv = System.Globalization.CultureInfo.InvariantCulture;
            bestOfferXml += "<ListingDetails>"
                + (req.AutoAcceptPrice is > 0 ? $"<BestOfferAutoAcceptPrice currencyID=\"USD\">{req.AutoAcceptPrice.Value.ToString("F2", inv)}</BestOfferAutoAcceptPrice>" : "")
                + (req.AutoDeclinePrice is > 0 ? $"<MinimumBestOfferPrice currencyID=\"USD\">{req.AutoDeclinePrice.Value.ToString("F2", inv)}</MinimumBestOfferPrice>" : "")
                + "</ListingDetails>";
        }

        var xml = $"""
            <?xml version="1.0" encoding="utf-8"?>
            <AddFixedPriceItemRequest xmlns="urn:ebay:apis:eBLBaseComponents">
              <Item>
                <Title>{Xe(SanitizeTitle(req.Title))}</Title>
                {(sku.Length == 0 ? "" : $"<SKU>{Xe(sku)}</SKU>")}
                {(string.IsNullOrWhiteSpace(req.Subtitle) ? "" : $"<SubTitle>{Xe(req.Subtitle)}</SubTitle>")}
                <Description>{descCdata}</Description>
                <PrimaryCategory><CategoryID>{Xe(categoryId)}</CategoryID></PrimaryCategory>
                {(string.IsNullOrWhiteSpace(req.SecondaryCategoryId) ? "" : $"<SecondaryCategory><CategoryID>{Xe(req.SecondaryCategoryId)}</CategoryID></SecondaryCategory>")}
                <ListingType>FixedPriceItem</ListingType>
                <ListingDuration>{duration}</ListingDuration>
                <StartPrice>{req.Price:F2}</StartPrice>
                <Currency>USD</Currency>
                <Country>{country}</Country>
                {(string.IsNullOrWhiteSpace(req.ItemLocationPostalCode) ? "" : $"<PostalCode>{Xe(req.ItemLocationPostalCode)}</PostalCode>")}
                <Location>{(string.IsNullOrWhiteSpace(req.ItemLocationPostalCode) ? CountryName(country) : Xe(req.ItemLocationPostalCode))}</Location>
                <DispatchTimeMax>{req.HandlingTimeBusinessDays}</DispatchTimeMax>
                <Quantity>{req.Quantity}</Quantity>
                <ConditionID>{condId}</ConditionID>
                {(string.IsNullOrWhiteSpace(req.ConditionDescription) ? "" : $"<ConditionDescription>{Xe(req.ConditionDescription)}</ConditionDescription>")}
                {aspectsXml}
                {pictureXml}
                {bestOfferXml}
                <SellerProfiles>
                  <SellerShippingProfile><ShippingProfileID>{fulfillmentId}</ShippingProfileID></SellerShippingProfile>
                  <SellerReturnProfile><ReturnProfileID>{returnId}</ReturnProfileID></SellerReturnProfile>
                  <SellerPaymentProfile><PaymentProfileID>{paymentId}</PaymentProfileID></SellerPaymentProfile>
                </SellerProfiles>
                {(req.QuantityLimitPerBuyer.HasValue ? $"<MaximumBuyerCount>{req.QuantityLimitPerBuyer}</MaximumBuyerCount>" : "")}
                {(req.PrivateListing ? "<HideFromSearch>true</HideFromSearch>" : "")}
              </Item>
            </AddFixedPriceItemRequest>
            """;

        var sanitizedDesc = SanitizeDescription(req.Description ?? "");
        log.Add("Info", "AFPI:Title", req.Title ?? "");
        // Log full description in chunks so nothing is missed
        var descChunks = Enumerable.Range(0, (sanitizedDesc.Length + 999) / 1000)
            .Select(i => sanitizedDesc.Substring(i * 1000, Math.Min(1000, sanitizedDesc.Length - i * 1000)));
        int chunk = 1;
        foreach (var c2 in descChunks)
            log.Add("Info", $"AFPI:Desc:{chunk++}", c2);

        var client  = httpClientFactory.CreateClient();

        // Longer than the 100-second default, deliberately, and this is the one place in the app
        // where a *longer* timeout is the safer choice. Giving up on AddFixedPriceItem does not
        // cancel it at eBay's end: a listing created just after we stopped waiting is live, invisible
        // to the app, and about to be duplicated by a seller who reasonably assumes it failed. Waiting
        // three minutes for a slow-but-successful publish costs patience; timing out on one costs a
        // second set of eBay fees and an oversell.
        client.Timeout = TimeSpan.FromMinutes(3);

        var request = new HttpRequestMessage(HttpMethod.Post, TradingEndpoint)
        {
            Content = new StringContent(xml, Encoding.UTF8, "text/xml")
        };
        request.Headers.Add("X-EBAY-API-CALL-NAME",           "AddFixedPriceItem");
        request.Headers.Add("X-EBAY-API-SITEID",              "0");
        request.Headers.Add("X-EBAY-API-COMPATIBILITY-LEVEL", "967");
        request.Headers.Add("X-EBAY-API-APP-NAME",            c.EbayClientId);
        request.Headers.Add("X-EBAY-API-DEV-NAME",            c.EbayDevId);
        request.Headers.Add("X-EBAY-API-CERT-NAME",           c.EbayClientSecret);
        request.Headers.Add("X-EBAY-API-IAF-TOKEN",           token);

        var response     = await client.SendAsync(request);
        var responseBody = await response.Content.ReadAsStringAsync();

        log.Add(response.IsSuccessStatusCode ? "Info" : "Warning",
            $"AddFixedPriceItem HTTP {(int)response.StatusCode}",
            responseBody[..Math.Min(500, responseBody.Length)]);

        if (!response.IsSuccessStatusCode)
            throw new Exception($"AddFixedPriceItem failed (HTTP {(int)response.StatusCode}): {responseBody}");

        var xdoc = XDocument.Parse(responseBody);
        var ack  = xdoc.Descendants(EbayNs + "Ack").FirstOrDefault()?.Value ?? "";
        if (ack == "Failure")
        {
            var errMsg = xdoc.Descendants(EbayNs + "LongMessage").FirstOrDefault()?.Value
                      ?? xdoc.Descendants(EbayNs + "ShortMessage").FirstOrDefault()?.Value
                      ?? responseBody;
            throw new Exception($"AddFixedPriceItem failed: {errMsg}");
        }

        var itemId = xdoc.Descendants(EbayNs + "ItemID").FirstOrDefault()?.Value ?? "";
        if (string.IsNullOrEmpty(itemId))
            throw new Exception($"AddFixedPriceItem: no ItemID in response. Ack={ack}");

        return itemId;
    }

    // ── Trading API: ReviseInventoryStatus (price/quantity-only revision) ──────
    // Listings pulled in via GetMyeBaySelling (see GetPagedArrayAsync/GetListingsAsync) were
    // created directly on eBay or through the Trading API, not through this app's Inventory API
    // flow — they have a real ItemID (ListingId) but no Inventory API offerId, so
    // UpdateListingAsync's PUT /sell/inventory/v1/offer/{offerId} call has nothing to target and
    // can't touch them at all. ReviseInventoryStatus is the Trading API's purpose-built call for
    // exactly this: bump price/quantity on an existing ItemID without re-submitting the whole
    // item (title, category, policies, etc.) — same HTTP/XML/header plumbing already proven
    // working in AddFixedPriceItemAsync above, just a much smaller payload.
    public async Task ReviseInventoryStatusAsync(string itemId, decimal price, int quantity)
    {
        var token = await GetOrRefreshTokenAsync();
        var c = creds.Get();

        var xml = $"""
            <?xml version="1.0" encoding="utf-8"?>
            <ReviseInventoryStatusRequest xmlns="urn:ebay:apis:eBLBaseComponents">
              <InventoryStatus>
                <ItemID>{Xe(itemId)}</ItemID>
                <StartPrice>{price:F2}</StartPrice>
                <Quantity>{quantity}</Quantity>
              </InventoryStatus>
            </ReviseInventoryStatusRequest>
            """;

        var client  = httpClientFactory.CreateClient();
        var request = new HttpRequestMessage(HttpMethod.Post, TradingEndpoint)
        {
            Content = new StringContent(xml, Encoding.UTF8, "text/xml")
        };
        request.Headers.Add("X-EBAY-API-CALL-NAME",           "ReviseInventoryStatus");
        request.Headers.Add("X-EBAY-API-SITEID",              "0");
        request.Headers.Add("X-EBAY-API-COMPATIBILITY-LEVEL", "967");
        request.Headers.Add("X-EBAY-API-APP-NAME",            c.EbayClientId);
        request.Headers.Add("X-EBAY-API-DEV-NAME",            c.EbayDevId);
        request.Headers.Add("X-EBAY-API-CERT-NAME",           c.EbayClientSecret);
        request.Headers.Add("X-EBAY-API-IAF-TOKEN",           token);

        var response     = await client.SendAsync(request);
        var responseBody = await response.Content.ReadAsStringAsync();

        log.Add(response.IsSuccessStatusCode ? "Info" : "Warning",
            $"ReviseInventoryStatus HTTP {(int)response.StatusCode}",
            responseBody[..Math.Min(500, responseBody.Length)]);

        if (!response.IsSuccessStatusCode)
            throw new Exception($"ReviseInventoryStatus failed (HTTP {(int)response.StatusCode}): {responseBody}");

        var xdoc = XDocument.Parse(responseBody);
        var ack  = xdoc.Descendants(EbayNs + "Ack").FirstOrDefault()?.Value ?? "";
        if (ack is "Failure")
        {
            var errMsg = xdoc.Descendants(EbayNs + "LongMessage").FirstOrDefault()?.Value
                      ?? xdoc.Descendants(EbayNs + "ShortMessage").FirstOrDefault()?.Value
                      ?? responseBody;
            throw new Exception($"ReviseInventoryStatus failed: {errMsg}");
        }
    }

    // ── Trading API: ReviseFixedPriceItem (a real edit of a live listing) ─────
    //
    // ReviseInventoryStatus above can only carry price and quantity. That made every other edit
    // a seller typed into the editor — title, description, condition, brand, item specifics —
    // vanish on the way to eBay while the call still came back Ack=Success and the UI said
    // "Published to eBay live". ReviseFixedPriceItem is the call that can actually change those
    // fields on an existing ItemID.
    //
    // Only send what the editor actually has. Two of these fields are destructive when sent
    // empty rather than omitted:
    //   • PictureDetails — sending it with no PictureURL strips every photo off the listing.
    //   • SellerProfiles — sending a profile ID that is blank is rejected outright, and this
    //     seller may not have business policies set at all.
    // So each block below is built only when there is something real to put in it. Omitting a
    // field in a Revise call leaves it untouched, which is exactly what an edit should do.
    /// <summary>
    /// Builds the ReviseFixedPriceItem body and the list of fields it carries. Pure and static so
    /// the payload can be asserted in tests: the bug this replaced was invisible from the outside
    /// — eBay answered Success — and was only ever findable by looking at what got sent.
    /// </summary>
    public static string BuildReviseFixedPriceItemXml(UpdateListingRequest req, out List<string> changed)
    {
        var fields = new List<string>();

        string Field(string name, string? value, string xml)
        {
            if (string.IsNullOrWhiteSpace(value)) return "";
            fields.Add(name);
            return xml;
        }

        var titleXml = Field("title", req.Title,
            $"<Title>{Xe(SanitizeTitle(req.Title))}</Title>");
        var subtitleXml = Field("subtitle", req.Subtitle,
            $"<SubTitle>{Xe(req.Subtitle)}</SubTitle>");
        var descXml = Field("description", req.Description,
            $"<Description><![CDATA[{SanitizeDescription(req.Description)}]]></Description>");
        var categoryXml = Field("category", req.CategoryId,
            $"<PrimaryCategory><CategoryID>{Xe(req.CategoryId)}</CategoryID></PrimaryCategory>");
        var condDescXml = Field("condition description", req.ConditionDescription,
            $"<ConditionDescription>{Xe(req.ConditionDescription)}</ConditionDescription>");

        var conditionXml = "";
        if (!string.IsNullOrWhiteSpace(req.Condition))
        {
            fields.Add("condition");
            conditionXml = $"<ConditionID>{ConditionId(req.Condition, IsMediaCategory(req.Category))}</ConditionID>";
        }

        // Price and quantity are the two that already worked; keep them, and only when sane.
        var priceXml = "";
        if (req.Price > 0) { fields.Add("price"); priceXml = $"<StartPrice>{req.Price:F2}</StartPrice>"; }
        var qtyXml = "";
        if (req.Quantity > 0) { fields.Add("quantity"); qtyXml = $"<Quantity>{req.Quantity}</Quantity>"; }

        var aspectsXml = "";
        if (req.ItemSpecifics.Count > 0)
        {
            fields.Add($"{req.ItemSpecifics.Count} item specific{(req.ItemSpecifics.Count == 1 ? "" : "s")}");
            aspectsXml = "<ItemSpecifics>" + string.Join("", req.ItemSpecifics.Select(kv =>
                $"<NameValueList><Name>{Xe(kv.Key)}</Name><Value>{Xe(kv.Value)}</Value></NameValueList>")) + "</ItemSpecifics>";
        }

        // Photos: only ever sent when we have real public URLs to send. See the note above.
        //
        // eBay's own image host is excluded outright, and that exclusion is load-bearing. Importing
        // a listing brings back one URL — the 140px gallery THUMBNAIL (…/s-l140.png), not the
        // full-size pictures. Feeding that back into a revise would replace an entire photo set
        // with a single postage-stamp image, on a live listing, permanently. A seller editing a
        // title would have destroyed the photographs on a listing with hundreds of sales and never
        // been told. Nothing the app imported from eBay ever needs sending back to eBay; only
        // pictures the seller actually supplied here do, and those are not hosted on ebayimg.com.
        var publicImageUrls = req.ImageUrls
            .Where(u => !string.IsNullOrWhiteSpace(u) && u.StartsWith("http", StringComparison.OrdinalIgnoreCase))
            .Where(u => !u.Contains("ebayimg.com", StringComparison.OrdinalIgnoreCase))
            .Take(24).ToList();
        var pictureXml = "";
        if (publicImageUrls.Count > 0)
        {
            fields.Add($"{publicImageUrls.Count} photo{(publicImageUrls.Count == 1 ? "" : "s")}");
            pictureXml = "<PictureDetails>" + string.Join("", publicImageUrls.Select(u =>
                $"<PictureURL>{Xe(u)}</PictureURL>")) + "</PictureDetails>";
        }

        changed = fields;
        return $"""
            <?xml version="1.0" encoding="utf-8"?>
            <ReviseFixedPriceItemRequest xmlns="urn:ebay:apis:eBLBaseComponents">
              <Item>
                <ItemID>{Xe(req.ListingId)}</ItemID>
                {titleXml}
                {subtitleXml}
                {descXml}
                {categoryXml}
                {priceXml}
                {qtyXml}
                {conditionXml}
                {condDescXml}
                {aspectsXml}
                {pictureXml}
              </Item>
            </ReviseFixedPriceItemRequest>
            """;
    }

    public async Task<EbayReviseResult> ReviseFixedPriceItemAsync(UpdateListingRequest req)
    {
        var token = await GetOrRefreshTokenAsync();
        var c = creds.Get();
        var xml = BuildReviseFixedPriceItemXml(req, out var changed);

        var client = httpClientFactory.CreateClient();
        client.Timeout = TimeSpan.FromMinutes(2);
        var request = new HttpRequestMessage(HttpMethod.Post, TradingEndpoint)
        {
            Content = new StringContent(xml, Encoding.UTF8, "text/xml")
        };
        request.Headers.Add("X-EBAY-API-CALL-NAME",           "ReviseFixedPriceItem");
        request.Headers.Add("X-EBAY-API-SITEID",              "0");
        request.Headers.Add("X-EBAY-API-COMPATIBILITY-LEVEL", "967");
        request.Headers.Add("X-EBAY-API-APP-NAME",            c.EbayClientId);
        request.Headers.Add("X-EBAY-API-DEV-NAME",            c.EbayDevId);
        request.Headers.Add("X-EBAY-API-CERT-NAME",           c.EbayClientSecret);
        request.Headers.Add("X-EBAY-API-IAF-TOKEN",           token);

        var response     = await client.SendAsync(request);
        var responseBody = await response.Content.ReadAsStringAsync();

        log.Add(response.IsSuccessStatusCode ? "Info" : "Warning",
            $"ReviseFixedPriceItem HTTP {(int)response.StatusCode}",
            responseBody[..Math.Min(800, responseBody.Length)]);

        if (!response.IsSuccessStatusCode)
            throw new Exception($"ReviseFixedPriceItem failed (HTTP {(int)response.StatusCode}): {responseBody}");

        var xdoc = XDocument.Parse(responseBody);
        var ack  = xdoc.Descendants(EbayNs + "Ack").FirstOrDefault()?.Value ?? "";

        if (ack is "Failure")
        {
            // eBay refuses individual fields for real reasons — a category that can no longer be
            // changed, a condition the category does not allow, a title over the limit. Carry its
            // own words back rather than a generic failure, because the seller can act on those.
            var errors = xdoc.Descendants(EbayNs + "Errors")
                .Select(e => e.Element(EbayNs + "LongMessage")?.Value
                          ?? e.Element(EbayNs + "ShortMessage")?.Value ?? "")
                .Where(m => !string.IsNullOrWhiteSpace(m))
                .Distinct()
                .ToList();
            throw new Exception($"eBay refused the revision: {(errors.Count > 0 ? string.Join(" ", errors) : responseBody)}");
        }

        // Ack=Warning means it went through but eBay dropped or adjusted something. That is not a
        // success worth reporting silently — it is the exact case that hid this bug for so long.
        var warnings = xdoc.Descendants(EbayNs + "Errors")
            .Where(e => (e.Element(EbayNs + "SeverityCode")?.Value ?? "") == "Warning")
            .Select(e => e.Element(EbayNs + "LongMessage")?.Value
                      ?? e.Element(EbayNs + "ShortMessage")?.Value ?? "")
            .Where(m => !string.IsNullOrWhiteSpace(m))
            .Distinct()
            .ToList();

        log.Add("Info", "eBay listing revised (Trading API)",
            $"Item {req.ListingId}: {string.Join(", ", changed)}");

        return new EbayReviseResult(req.ListingId, changed, warnings);
    }

    // ── Fulfillment API: the orders that already happened ─────────────────────
    // Everything else in this class looks at listings — what is for sale. This reads what SOLD, and
    // it is the only source in the app for what eBay actually charged: the Order resource carries
    // totalMarketplaceFee, the real fee on the real sale, rather than the 13.25%-ish estimate every
    // forecast in this app has to work from. That is the difference between "you probably made
    // about $X" and "you made $X".
    //
    // Uses the sell.fulfillment scope, which this app has requested since before this feature
    // existed, so no seller has to reconnect for it.

    /// <summary>
    /// The seller's orders created in the last <paramref name="days"/> days, reduced to the fields
    /// the earnings tracker needs.
    /// </summary>
    /// <remarks>
    /// Paged to a hard ceiling rather than "until eBay stops": a seller with years of history and
    /// a large <paramref name="days"/> would otherwise turn one button into hundreds of requests.
    /// </remarks>
    public async Task<List<EbayOrderSummary>> GetOrdersAsync(int days, int maxOrders = 1000, CancellationToken ct = default)
    {
        days = Math.Clamp(days, 1, 730);
        maxOrders = Math.Clamp(maxOrders, 1, 2000);

        var token = await GetOrRefreshTokenAsync();
        var client = httpClientFactory.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        client.DefaultRequestHeaders.Add("X-EBAY-C-MARKETPLACE-ID", "EBAY_US");

        // eBay wants the range in UTC with a literal Z and no fractional seconds; a round-trip "O"
        // format is rejected.
        var since = DateTimeOffset.UtcNow.AddDays(-days).ToUniversalTime().ToString("yyyy-MM-ddTHH:mm:ss.fffZ");
        var filter = Uri.EscapeDataString($"creationdate:[{since}..]");

        var orders = new List<EbayOrderSummary>();
        const int limit = 200;
        var offset = 0;

        while (orders.Count < maxOrders)
        {
            ct.ThrowIfCancellationRequested();

            var response = await client.GetAsync(
                $"{BaseUrl}/sell/fulfillment/v1/order?filter={filter}&limit={limit}&offset={offset}", ct);
            var body = await response.Content.ReadAsStringAsync(ct);

            if (!response.IsSuccessStatusCode)
            {
                log.Add("Warning", $"Fulfillment order search HTTP {(int)response.StatusCode}",
                    body[..Math.Min(600, body.Length)]);

                if (IsPermissionFailure(response, body))
                    throw new EbayPermissionException(
                        "Your saved eBay connection doesn't include permission to read your orders. " +
                        "Click \"Log into eBay\" to reconnect — that grants it, and nothing else changes.");

                throw new Exception($"eBay couldn't return your orders: {ExtractRestError(body)}");
            }

            using var doc = JsonDocument.Parse(body);
            if (!doc.RootElement.TryGetProperty("orders", out var array) || array.ValueKind != JsonValueKind.Array)
                break;

            var page = 0;
            foreach (var element in array.EnumerateArray())
            {
                page++;
                var order = ParseOrder(element);
                if (order is not null) orders.Add(order);
            }

            if (page < limit) break;
            offset += limit;
        }

        log.Add("Info", $"Read {orders.Count} eBay order(s) from the last {days} day(s)",
            $"{orders.Count(o => o.TotalMarketplaceFee.HasValue)} carried eBay's own fee figure");

        return orders;
    }

    private static EbayOrderSummary? ParseOrder(JsonElement element)
    {
        var orderId = Str(element, "orderId");
        if (string.IsNullOrWhiteSpace(orderId)) return null;

        var order = new EbayOrderSummary
        {
            OrderId = orderId,
            LegacyOrderId = Str(element, "legacyOrderId"),
            PaymentStatus = Str(element, "orderPaymentStatus"),
            TotalMarketplaceFee = Amount(element, "totalMarketplaceFee"),
        };

        order.CreationDate = DateTimeOffset.TryParse(Str(element, "creationDate"), out var created)
            ? created : DateTimeOffset.UtcNow;

        if (element.TryGetProperty("cancelStatus", out var cancel))
            order.CancelState = Str(cancel, "cancelState");

        if (element.TryGetProperty("pricingSummary", out var pricing))
            order.OrderTotal = Amount(pricing, "total") ?? 0m;

        if (!element.TryGetProperty("lineItems", out var lines) || lines.ValueKind != JsonValueKind.Array)
            return order;

        foreach (var line in lines.EnumerateArray())
        {
            var lineItem = new EbayOrderLineItem
            {
                LineItemId = Str(line, "lineItemId"),
                LegacyItemId = Str(line, "legacyItemId"),
                Sku = Str(line, "sku"),
                Title = Str(line, "title"),
                Quantity = line.TryGetProperty("quantity", out var q) && q.TryGetInt32(out var qty) ? Math.Max(1, qty) : 1,
                // lineItemCost is goods only. `total` would fold in eBay-collected sales tax, which
                // the seller never receives, and counting it would inflate both revenue and margin.
                LineItemCost = Amount(line, "lineItemCost") ?? 0m,
            };

            if (line.TryGetProperty("deliveryCost", out var delivery))
                lineItem.ShippingCharged = Amount(delivery, "shippingCost") ?? 0m;

            if (line.TryGetProperty("refunds", out var refunds) && refunds.ValueKind == JsonValueKind.Array)
                foreach (var refund in refunds.EnumerateArray())
                    lineItem.RefundedAmount += Amount(refund, "amount") ?? 0m;

            if (!string.IsNullOrWhiteSpace(lineItem.LineItemId)) order.LineItems.Add(lineItem);
        }

        return order;
    }

    // eBay REST money is {"value": "12.34", "currency": "USD"} — a STRING, so GetDecimal on the
    // element throws. Missing and unparseable both mean "eBay didn't tell us", which is a different
    // answer from zero and is carried as null.
    private static decimal? Amount(JsonElement el, string prop)
    {
        if (!el.TryGetProperty(prop, out var money) || money.ValueKind != JsonValueKind.Object) return null;
        if (!money.TryGetProperty("value", out var value)) return null;

        return value.ValueKind switch
        {
            JsonValueKind.Number => value.GetDecimal(),
            JsonValueKind.String when decimal.TryParse(value.GetString(),
                System.Globalization.NumberStyles.Any, System.Globalization.CultureInfo.InvariantCulture, out var parsed) => parsed,
            _ => null,
        };
    }

    // ── Negotiation API: offers to the people watching a listing ──────────────
    // eBay's Send Offer to Interested Buyers. The two calls below are the whole API surface for
    // it: ask which listings currently have an audience worth offering to, then send one.
    //
    // Both need the sell.negotiation OAuth scope, which older saved connections in this app do not
    // carry (it was added to GetAuthorizationUrl alongside this feature). eBay answers a token
    // without it with a 403, so that case is separated out into EbayPermissionException and turned
    // into "reconnect eBay" rather than a raw HTTP error nobody can act on.

    /// <summary>
    /// The listing IDs eBay says are eligible for an offer to interested buyers right now, or null
    /// when eBay could not be asked.
    /// </summary>
    /// <remarks>
    /// Null is a real answer and is carried through to the UI as "unknown", never flattened to an
    /// empty list: an empty list means "eBay says none of your listings qualify", and showing that
    /// when the call actually failed would tell a seller with fifty watched listings that they have
    /// no offers to send.
    /// </remarks>
    public async Task<List<string>?> GetOfferEligibleListingIdsAsync()
    {
        var token = await GetOrRefreshTokenAsync();
        var client = httpClientFactory.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        client.DefaultRequestHeaders.Add("X-EBAY-C-MARKETPLACE-ID", "EBAY_US");

        var ids = new List<string>();
        const int limit = 100;
        var offset = 0;

        while (offset < 2000)
        {
            var response = await client.GetAsync(
                $"{BaseUrl}/sell/negotiation/v1/find_eligible_items?limit={limit}&offset={offset}");
            var body = await response.Content.ReadAsStringAsync();

            if (!response.IsSuccessStatusCode)
            {
                log.Add("Warning", $"find_eligible_items HTTP {(int)response.StatusCode}",
                    body[..Math.Min(600, body.Length)]);

                if (IsPermissionFailure(response, body))
                    throw new EbayPermissionException(
                        "Your saved eBay connection doesn't include permission to send offers to watchers. " +
                        "Click \"Log into eBay\" to reconnect — that grants it, and nothing else changes.");

                return null;
            }

            using var doc = JsonDocument.Parse(body);
            var root = doc.RootElement;
            if (!root.TryGetProperty("eligibleItems", out var items) || items.ValueKind != JsonValueKind.Array)
                break;

            var page = 0;
            foreach (var item in items.EnumerateArray())
            {
                page++;
                var listingId = Str(item, "listingId");
                if (!string.IsNullOrWhiteSpace(listingId)) ids.Add(listingId);
            }

            if (page < limit) break;
            offset += limit;
        }

        log.Add("Info", $"eBay reports {ids.Count} listing(s) eligible for an offer to watchers", "");
        return ids;
    }

    /// <summary>
    /// Sends one private, time-limited discount to everyone watching a listing. Returns eBay's
    /// offer ID.
    /// </summary>
    /// <remarks>
    /// The public price is untouched — this is the whole reason the feature exists. If no watcher
    /// accepts, the seller has given away nothing.
    /// </remarks>
    public async Task<string> SendOfferToWatchersAsync(
        string listingId, int discountPercent, string? message, int quantity, bool allowCounterOffer)
    {
        var token = await GetOrRefreshTokenAsync();
        var client = httpClientFactory.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        client.DefaultRequestHeaders.Add("X-EBAY-C-MARKETPLACE-ID", "EBAY_US");

        var payload = new
        {
            offeredItems = new[]
            {
                new
                {
                    listingId,
                    // eBay takes the discount as a whole-percent string, not a target price.
                    discountPercentage = discountPercent.ToString(System.Globalization.CultureInfo.InvariantCulture),
                    quantity = Math.Max(1, quantity),
                }
            },
            // Omitted rather than guessed: eBay applies its own default expiry (48 hours at the
            // time of writing), and pinning a duration it later stops accepting would fail the send.
            message = string.IsNullOrWhiteSpace(message) ? null : message.Trim(),
            allowCounterOffer,
        };

        var content = new StringContent(JsonSerializer.Serialize(payload, _json), Encoding.UTF8, "application/json");
        content.Headers.Add("Content-Language", "en-US");

        var response = await client.PostAsync(
            $"{BaseUrl}/sell/negotiation/v1/send_offer_to_interested_buyers", content);
        var body = await response.Content.ReadAsStringAsync();

        log.Add(response.IsSuccessStatusCode ? "Info" : "Warning",
            $"send_offer_to_interested_buyers HTTP {(int)response.StatusCode}",
            $"{listingId} at {discountPercent}% off — {body[..Math.Min(600, body.Length)]}");

        if (!response.IsSuccessStatusCode)
        {
            if (IsPermissionFailure(response, body))
                throw new EbayPermissionException(
                    "Your saved eBay connection doesn't include permission to send offers to watchers. " +
                    "Click \"Log into eBay\" to reconnect — that grants it, and nothing else changes.");

            throw new Exception($"eBay refused the offer: {ExtractRestError(body)}");
        }

        using var doc = JsonDocument.Parse(body);
        if (doc.RootElement.TryGetProperty("offers", out var offers)
            && offers.ValueKind == JsonValueKind.Array && offers.GetArrayLength() > 0)
            return Str(offers[0], "offerId");

        return "";
    }

    // A token that predates a scope, not a broken request. eBay signals it with a 403, and (on some
    // paths) with a 400 whose message names the missing permission.
    private static bool IsPermissionFailure(HttpResponseMessage response, string body) =>
        response.StatusCode == System.Net.HttpStatusCode.Forbidden
        || body.Contains("insufficient permission", StringComparison.OrdinalIgnoreCase)
        || body.Contains("Insufficient permissions", StringComparison.OrdinalIgnoreCase);

    // eBay's REST errors are a JSON envelope; the useful sentence is inside it.
    private static string ExtractRestError(string body)
    {
        try
        {
            using var doc = JsonDocument.Parse(body);
            if (doc.RootElement.TryGetProperty("errors", out var errors)
                && errors.ValueKind == JsonValueKind.Array && errors.GetArrayLength() > 0)
            {
                var first = errors[0];
                var message = Str(first, "message");
                var longMessage = Str(first, "longMessage");
                var text = string.IsNullOrWhiteSpace(longMessage) ? message : longMessage;
                if (!string.IsNullOrWhiteSpace(text)) return text;
            }
        }
        catch (JsonException) { /* not JSON — fall through to the raw body */ }

        return body[..Math.Min(300, body.Length)];
    }

    private async Task CreateInventoryItemAsync(HttpClient client, PostListingRequest req, string sku, string? locationKey = null)
    {
        var totalOz = req.WeightLbs * 16 + req.WeightOz;

        object? packageWeightAndSize = (totalOz > 0 || req.PackageLengthIn > 0) ? new
        {
            dimensions = req.PackageLengthIn > 0 ? new
            {
                height = (double)req.PackageHeightIn,
                length = (double)req.PackageLengthIn,
                width  = (double)req.PackageWidthIn,
                unit   = "INCH"
            } : null,
            weight      = totalOz > 0 ? new { value = (double)totalOz, unit = "OUNCE" } : null,
            packageType = string.IsNullOrEmpty(req.PackageType) ? null : req.PackageType
        } : null;

        var country = string.IsNullOrWhiteSpace(req.ItemLocationCountry) ? "US" : req.ItemLocationCountry;
        // Use registered merchant location key when available (required for production publish)
        object itemLocation = !string.IsNullOrEmpty(locationKey)
            ? new { locationId = locationKey }
            : string.IsNullOrWhiteSpace(req.ItemLocationPostalCode)
                ? (object)new { country }
                : new { postalCode = req.ItemLocationPostalCode, country };

        var payload = new
        {
            availability = new { shipToLocationAvailability = new { quantity = req.Quantity } },
            condition    = req.Condition,
            conditionDescription = string.IsNullOrWhiteSpace(req.ConditionDescription) ? null : req.ConditionDescription,
            itemLocation,
            packageWeightAndSize,
            product = new
            {
                title       = req.Title,
                subtitle    = string.IsNullOrWhiteSpace(req.Subtitle) ? null : req.Subtitle,
                description = TruncateDescription(req.Description),
                brand       = string.IsNullOrWhiteSpace(req.Brand) ? null : req.Brand,
                mpn         = string.IsNullOrWhiteSpace(req.Mpn) ? null : req.Mpn,
                upc         = string.IsNullOrEmpty(req.Upc)  ? null : new[] { req.Upc },
                ean         = string.IsNullOrEmpty(req.Ean)  ? null : new[] { req.Ean },
                isbn        = string.IsNullOrEmpty(req.Isbn) ? null : new[] { req.Isbn },
                aspects     = req.ItemSpecifics.Count > 0
                    ? req.ItemSpecifics.ToDictionary(k => k.Key, k => new[] { k.Value })
                    : null,
                imageUrls = req.ImageUrls.Count > 0 ? req.ImageUrls : null
            }
        };

        var request = new HttpRequestMessage(HttpMethod.Put,
            $"{BaseUrl}/sell/inventory/v1/inventory_item/{Uri.EscapeDataString(sku)}")
        {
            Content = new StringContent(JsonSerializer.Serialize(payload, _json), Encoding.UTF8, "application/json")
        };
        request.Content.Headers.Add("Content-Language", "en-US");

        var response = await client.SendAsync(request);
        var responseBody = await response.Content.ReadAsStringAsync();
        log.Add(response.IsSuccessStatusCode ? "Info" : "Warning",
            $"CreateInventoryItem HTTP {(int)response.StatusCode}",
            response.IsSuccessStatusCode
                ? $"SKU: {sku}"
                : responseBody[..Math.Min(600, responseBody.Length)]);

        if (!response.IsSuccessStatusCode)
            throw new Exception($"Inventory item failed (HTTP {(int)response.StatusCode}): {responseBody}");
    }

    private async Task<string> CreateOfferAsync(HttpClient client, PostListingRequest req, string sku)
    {
        var c = creds.Get();

        // Per-listing IDs take priority; fall back to saved credentials
        var fulfillmentId = !string.IsNullOrWhiteSpace(req.FulfillmentPolicyId) ? req.FulfillmentPolicyId : c.EbayFulfillmentPolicyId;
        var paymentId     = !string.IsNullOrWhiteSpace(req.PaymentPolicyId)     ? req.PaymentPolicyId     : c.EbayPaymentPolicyId;
        var returnId      = !string.IsNullOrWhiteSpace(req.ReturnPolicyId)      ? req.ReturnPolicyId      : c.EbayReturnPolicyId;

        var missing = new List<string>();
        if (string.IsNullOrWhiteSpace(fulfillmentId)) missing.Add("Fulfillment Policy ID");
        if (string.IsNullOrWhiteSpace(paymentId))     missing.Add("Payment Policy ID");
        if (string.IsNullOrWhiteSpace(returnId))      missing.Add("Return Policy ID");
        if (missing.Count > 0)
            throw new InvalidOperationException(
                $"eBay Seller Policies not configured: {string.Join(", ", missing)}. " +
                "Open Settings → eBay Seller Policies and select policies, or pick them in the New Listing form.");

        var duration = req.ListingFormat == "FIXED_PRICE" ? "GTC" : $"DAYS_{req.DurationDays}";

        var payload = new
        {
            sku,
            marketplaceId    = "EBAY_US",
            format           = req.ListingFormat,
            availableQuantity = req.Quantity,
            categoryId       = req.CategoryId,
            secondaryCategoryId = string.IsNullOrEmpty(req.SecondaryCategoryId) ? null : req.SecondaryCategoryId,
            listingDescription = req.Description,
            listingPolicies  = new
            {
                fulfillmentPolicyId = fulfillmentId,
                paymentPolicyId     = paymentId,
                returnPolicyId      = returnId
            },
            pricingSummary   = new { price = new { value = req.Price.ToString("F2"), currency = "USD" } },
            listingDuration  = duration,
            quantityLimitPerBuyer = req.QuantityLimitPerBuyer,
            hideBuyerDetails = req.PrivateListing ? true : (bool?)null,
            bestOfferTerms   = req.BestOfferEnabled ? new
            {
                bestOfferEnabled  = true,
                autoAcceptPrice   = req.AutoAcceptPrice.HasValue  ? new { value = req.AutoAcceptPrice.Value.ToString("F2"),  currency = "USD" } : null,
                autoDeclinePrice  = req.AutoDeclinePrice.HasValue ? new { value = req.AutoDeclinePrice.Value.ToString("F2"), currency = "USD" } : null
            } : null,
            charity = req.CharityDonationPercentage > 0 && !string.IsNullOrEmpty(req.CharityId)
                ? new { charityId = req.CharityId, donationPercentage = req.CharityDonationPercentage.ToString() }
                : null
        };

        var offerContent = new StringContent(JsonSerializer.Serialize(payload, _json), Encoding.UTF8, "application/json");
        offerContent.Headers.Add("Content-Language", "en-US");
        var response = await client.PostAsync($"{BaseUrl}/sell/inventory/v1/offer", offerContent);

        var offerBody = await response.Content.ReadAsStringAsync();
        log.Add(response.IsSuccessStatusCode ? "Info" : "Warning",
            $"CreateOffer HTTP {(int)response.StatusCode}",
            response.IsSuccessStatusCode
                ? offerBody[..Math.Min(200, offerBody.Length)]
                : offerBody[..Math.Min(600, offerBody.Length)]);

        if (!response.IsSuccessStatusCode)
            throw new Exception($"Create offer failed (HTTP {(int)response.StatusCode}): {offerBody}");

        using var offerDoc = JsonDocument.Parse(offerBody);
        return offerDoc.RootElement.GetProperty("offerId").GetString() ?? "";
    }

    public async Task<SellerHubDraftResult> CreateSellerHubDraftAsync(PostListingRequest req)
    {
        var token = await GetOrRefreshTokenAsync();
        var client = httpClientFactory.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        client.DefaultRequestHeaders.Add("X-EBAY-C-MARKETPLACE-ID", "EBAY_US");

        var payload = new
        {
            product = new
            {
                title       = req.Title,
                subtitle    = string.IsNullOrWhiteSpace(req.Subtitle)     ? null : req.Subtitle,
                description = string.IsNullOrWhiteSpace(req.Description)  ? null : req.Description,
                imageUrls   = req.ImageUrls.Count > 0 ? req.ImageUrls : null,
                brand       = string.IsNullOrWhiteSpace(req.Brand) ? null : req.Brand,
                mpn         = string.IsNullOrWhiteSpace(req.Mpn)   ? null : req.Mpn,
                upc         = string.IsNullOrEmpty(req.Upc)  ? null : new[] { req.Upc },
                ean         = string.IsNullOrEmpty(req.Ean)  ? null : new[] { req.Ean },
                isbn        = string.IsNullOrEmpty(req.Isbn) ? null : new[] { req.Isbn },
                aspects     = req.ItemSpecifics.Count > 0
                    ? req.ItemSpecifics.ToDictionary(k => k.Key, k => new[] { k.Value })
                    : null,
            },
            categoryId           = string.IsNullOrEmpty(req.CategoryId)          ? null : req.CategoryId,
            condition            = string.IsNullOrEmpty(req.Condition)            ? null : req.Condition,
            conditionDescription = string.IsNullOrEmpty(req.ConditionDescription) ? null : req.ConditionDescription,
            format               = string.IsNullOrEmpty(req.ListingFormat)        ? "FIXED_PRICE" : req.ListingFormat,
            listingDescription   = string.IsNullOrWhiteSpace(req.Description)    ? null : TruncateDescription(req.Description),
            price                = req.Price > 0 ? new { value = req.Price.ToString("F2"), currency = "USD" } : null,
        };

        var content = new StringContent(JsonSerializer.Serialize(payload, _json), Encoding.UTF8, "application/json");
        content.Headers.Add("Content-Language", "en-US");

        var response = await client.PostAsync($"{BaseUrl}/sell/listing/v1_beta/item_draft", content);
        var body = await response.Content.ReadAsStringAsync();

        log.Add(response.IsSuccessStatusCode ? "Info" : "Warning",
            $"CreateSellerHubDraft HTTP {(int)response.StatusCode}",
            response.IsSuccessStatusCode
                ? body[..Math.Min(200, body.Length)]
                : body[..Math.Min(600, body.Length)]);

        if (!response.IsSuccessStatusCode)
            throw new Exception($"Seller Hub draft failed (HTTP {(int)response.StatusCode}): {body}");

        using var doc = JsonDocument.Parse(body);
        var draftId      = doc.RootElement.TryGetProperty("item_draft_id",  out var id)  ? id.GetString()  ?? "" : "";
        var sellerHubUrl = doc.RootElement.TryGetProperty("seller_hub_url", out var url) ? url.GetString() ?? "" : "";

        return new SellerHubDraftResult(draftId, sellerHubUrl);
    }

    public async Task<EbayReviseResult> UpdateListingAsync(UpdateListingRequest req)
    {
        // No Inventory API offerId means this listing wasn't created through that API (imported
        // via GetMyeBaySelling instead — see the ReviseInventoryStatusAsync comment above for
        // why), so the offer/{offerId} PUT below has nothing to target and the edit has to go
        // through the Trading API against the ItemID.
        //
        // This used to call ReviseInventoryStatusAsync, which carries price and quantity and
        // nothing else. Every other edit — title, description, condition, specifics — was dropped
        // here, silently, while eBay returned Success and the seller was told it published. Most
        // of a seller's catalogue is imported, so for most listings the editor did nothing.
        if (string.IsNullOrWhiteSpace(req.OfferId) && !string.IsNullOrWhiteSpace(req.ListingId))
            return await ReviseFixedPriceItemAsync(req);

        var token = !string.IsNullOrWhiteSpace(req.EbayToken) ? req.EbayToken : await GetOrRefreshTokenAsync();
        var client = httpClientFactory.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);

        await CreateInventoryItemAsync(client, req, req.Sku);

        var c = creds.Get();
        var duration = req.ListingFormat == "FIXED_PRICE" ? "GTC" : $"DAYS_{req.DurationDays}";
        var payload = new
        {
            availableQuantity  = req.Quantity,
            categoryId         = req.CategoryId,
            secondaryCategoryId = string.IsNullOrEmpty(req.SecondaryCategoryId) ? null : req.SecondaryCategoryId,
            listingDescription = req.Description,
            listingPolicies    = new
            {
                fulfillmentPolicyId = c.EbayFulfillmentPolicyId,
                paymentPolicyId     = c.EbayPaymentPolicyId,
                returnPolicyId      = c.EbayReturnPolicyId
            },
            pricingSummary     = new { price = new { value = req.Price.ToString("F2"), currency = "USD" } },
            listingDuration    = duration,
            marketplaceId      = "EBAY_US",
            format             = req.ListingFormat,
            quantityLimitPerBuyer = req.QuantityLimitPerBuyer,
            hideBuyerDetails   = req.PrivateListing ? true : (bool?)null,
            bestOfferTerms     = req.BestOfferEnabled ? new
            {
                bestOfferEnabled  = true,
                autoAcceptPrice   = req.AutoAcceptPrice.HasValue  ? new { value = req.AutoAcceptPrice.Value.ToString("F2"),  currency = "USD" } : null,
                autoDeclinePrice  = req.AutoDeclinePrice.HasValue ? new { value = req.AutoDeclinePrice.Value.ToString("F2"), currency = "USD" } : null
            } : null
        };

        var response = await client.PutAsync(
            $"{BaseUrl}/sell/inventory/v1/offer/{Uri.EscapeDataString(req.OfferId)}",
            new StringContent(JsonSerializer.Serialize(payload, _json), Encoding.UTF8, "application/json"));

        if (!response.IsSuccessStatusCode)
            throw new Exception($"Update offer failed: {await response.Content.ReadAsStringAsync()}");

        return new EbayReviseResult(req.ListingId, ["the whole offer"], []);
    }

    // ── Paging helper ─────────────────────────────────────────────────────────

    private async Task<List<JsonElement>> GetPagedArrayAsync(HttpClient client, string path, string arrayName, int limit)
    {
        var results = new List<JsonElement>();
        var separator = path.Contains('?') ? '&' : '?';
        var offset = 0;

        while (true)
        {
            var url = $"{BaseUrl}{path}{separator}limit={limit}&offset={offset}";
            var response = await client.GetAsync(url);
            if (!response.IsSuccessStatusCode)
            {
                var body = await response.Content.ReadAsStringAsync();
                throw new Exception($"eBay {arrayName} API returned HTTP {(int)response.StatusCode}: {body}");
            }

            var json = await response.Content.ReadAsStringAsync();
            using var doc = JsonDocument.Parse(json);
            var pageCount = 0;
            if (doc.RootElement.TryGetProperty(arrayName, out var items))
            {
                foreach (var item in items.EnumerateArray())
                {
                    results.Add(item.Clone());
                    pageCount++;
                }
            }

            if (pageCount == 0 || !doc.RootElement.TryGetProperty("next", out _))
                break;

            offset += pageCount;
        }

        return results;
    }

    private static bool IsActivePublishedOffer(JsonElement offer)
    {
        if (!Str(offer, "status").Equals("PUBLISHED", StringComparison.OrdinalIgnoreCase))
            return false;

        return offer.TryGetProperty("listing", out var listing) &&
            Str(listing, "listingStatus").Equals("ACTIVE", StringComparison.OrdinalIgnoreCase);
    }

    // ── OAuth URL helpers ─────────────────────────────────────────────────────

    private string GetOAuthRedirectUri(bool forceProduction)
    {
        var c = creds.Get();
        if (string.IsNullOrWhiteSpace(c.EbayRuName))
            throw new InvalidOperationException("eBay RuName is not configured. Open Settings to add it.");
        return c.EbayRuName;
    }

    private static (string Code, string State) ParseProductionRedirectUrl(string redirectUrl)
    {
        if (!Uri.TryCreate(redirectUrl, UriKind.Absolute, out var uri))
            throw new InvalidOperationException("Paste the full eBay OAuth redirect URL you were sent to after login.");

        if (!uri.Scheme.Equals("https", StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("Redirect URL must be an https:// URL.");

        var query = QueryHelpers.ParseQuery(uri.Query);
        var code  = query.TryGetValue("code",  out var cv) ? cv.ToString() : "";
        var state = query.TryGetValue("state", out var sv) ? sv.ToString() : "";

        if (string.IsNullOrWhiteSpace(code))
            throw new InvalidOperationException("The pasted URL does not contain a code parameter. Copy the full redirect URL.");

        return (code, state);
    }

    // Truncates description to eBay's 4000-char limit, ending at a tag boundary when possible
    private static string TruncateDescription(string? description, int max = 4000)
    {
        if (string.IsNullOrEmpty(description) || description.Length <= max) return description ?? "";
        // Try to cut before an opening tag within the last 200 chars of the limit
        var tagPos = description.LastIndexOf('<', max - 1);
        if (tagPos > max - 200) return description[..tagPos].TrimEnd();
        return description[..max];
    }

    // Extracts a string from a JSON element property
    private static string Str(JsonElement el, string prop) =>
        el.TryGetProperty(prop, out var v) ? v.GetString() ?? "" : "";

    // ── Fetch existing eBay listing by item ID ────────────────────────────────

    public async Task<ListingData> GetItemAsync(string itemId, CancellationToken ct = default)
    {
        var token = await GetOrRefreshTokenAsync();
        var c     = creds.Get();

        var xml = $"""
            <?xml version="1.0" encoding="utf-8"?>
            <GetItemRequest xmlns="urn:ebay:apis:eBLBaseComponents">
              <ItemID>{itemId}</ItemID>
              <DetailLevel>ReturnAll</DetailLevel>
              <IncludeItemSpecifics>true</IncludeItemSpecifics>
            </GetItemRequest>
            """;

        var client  = httpClientFactory.CreateClient();
        var request = new HttpRequestMessage(HttpMethod.Post, TradingEndpoint)
        {
            Content = new StringContent(xml, Encoding.UTF8, "text/xml")
        };
        request.Headers.Add("X-EBAY-API-CALL-NAME",           "GetItem");
        request.Headers.Add("X-EBAY-API-SITEID",              "0");
        request.Headers.Add("X-EBAY-API-COMPATIBILITY-LEVEL", "967");
        request.Headers.Add("X-EBAY-API-APP-NAME",            c.EbayClientId);
        request.Headers.Add("X-EBAY-API-DEV-NAME",            c.EbayDevId);
        request.Headers.Add("X-EBAY-API-CERT-NAME",           c.EbayClientSecret);
        request.Headers.Add("X-EBAY-API-IAF-TOKEN",           token);

        var response = await client.SendAsync(request, ct);
        var body     = await response.Content.ReadAsStringAsync(ct);

        log.Add(response.IsSuccessStatusCode ? "Info" : "Warning",
            $"GetItem HTTP {(int)response.StatusCode}", body[..Math.Min(300, body.Length)]);

        if (!response.IsSuccessStatusCode)
            throw new Exception($"GetItem failed (HTTP {(int)response.StatusCode})");

        var xdoc = XDocument.Parse(body);
        var item = xdoc.Descendants(EbayNs + "Item").FirstOrDefault()
            ?? throw new Exception("No Item element in GetItem response");

        string XS(string name) => item.Element(EbayNs + name)?.Value ?? "";

        var categoryId   = item.Element(EbayNs + "PrimaryCategory")?.Element(EbayNs + "CategoryID")?.Value ?? "";
        var categoryName = item.Element(EbayNs + "PrimaryCategory")?.Element(EbayNs + "CategoryName")?.Value ?? "";
        var price        = decimal.TryParse(
                               item.Descendants(EbayNs + "StartPrice").FirstOrDefault()?.Value ?? "",
                               System.Globalization.NumberStyles.Any,
                               System.Globalization.CultureInfo.InvariantCulture, out var p) ? p : 0;
        // Always default to 1 when importing — eBay's Quantity field is a running GTC total,
        // not the seller's intended stock for a new listing
        var qty = 1;

        // Map Trading API ConditionID → our enum
        var conditionId = XS("ConditionID");
        var condition = conditionId switch
        {
            "1000" => "NEW",
            "2000" or "2500" => "LIKE_NEW",
            "3000" => "USED_EXCELLENT",
            "4000" => "USED_VERY_GOOD",
            "5000" => "USED_GOOD",
            "6000" => "USED_ACCEPTABLE",
            "7000" => "FOR_PARTS_OR_NOT_WORKING",
            _ => "USED_EXCELLENT"
        };

        // Picture URLs
        var imageUrls = item.Descendants(EbayNs + "PictureURL")
            .Select(e => e.Value)
            .Where(u => !string.IsNullOrEmpty(u))
            .Take(6)
            .ToList();

        // Item Specifics
        var specifics = new Dictionary<string, string>();
        foreach (var nvl in item.Descendants(EbayNs + "NameValueList"))
        {
            var name  = nvl.Element(EbayNs + "Name")?.Value ?? "";
            var value = nvl.Element(EbayNs + "Value")?.Value ?? "";
            if (!string.IsNullOrEmpty(name) && !string.IsNullOrEmpty(value))
                specifics[name] = value;
        }

        var brand = specifics.TryGetValue("Brand", out var b) ? b : "";
        var mpn   = specifics.TryGetValue("MPN",   out var m) ? m : "";

        return new ListingData
        {
            Title           = XS("Title"),
            Category        = categoryName,
            CategoryId      = categoryId,
            Condition       = condition,
            ConditionDescription = XS("ConditionDescription"),
            Description     = XS("Description"),
            Price           = price,
            Quantity        = qty > 0 ? qty : 1,
            Brand           = brand,
            Mpn             = mpn,
            ItemSpecifics   = specifics,
            ImageUrls       = imageUrls,
            BestOfferEnabled = item.Element(EbayNs + "BestOfferDetails")
                                   ?.Element(EbayNs + "BestOfferEnabled")?.Value
                                   ?.Equals("true", StringComparison.OrdinalIgnoreCase) ?? false,
            ImageType = "webpage_screenshot"
        };
    }

    // ── Category suggestions ──────────────────────────────────────────────────

    private string? _categoryTreeId;

    // Taxonomy is shared marketplace data. Hosted sellers can draft before granting selling access.
    private Task<string> GetTaxonomyTokenAsync() => HostedAuth.IsHostedBuild
        ? GetBrowseApplicationTokenAsync()
        : GetOrRefreshTokenAsync();

    public async Task<List<CategorySuggestion>> GetCategorySuggestionsAsync(string query)
    {
        var token = await GetTaxonomyTokenAsync();
        var client = httpClientFactory.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);

        // Cache tree ID per app lifetime
        if (_categoryTreeId == null)
        {
            var treeRes  = await client.GetStringAsync($"{BaseUrl}/commerce/taxonomy/v1/get_default_category_tree_id?marketplace_id=EBAY_US");
            using var td = JsonDocument.Parse(treeRes);
            _categoryTreeId = td.RootElement.TryGetProperty("categoryTreeId", out var v) ? v.GetString() ?? "0" : "0";
        }

        var url = $"{BaseUrl}/commerce/taxonomy/v1/category_tree/{_categoryTreeId}/get_category_suggestions" +
                  $"?q={Uri.EscapeDataString(query)}";

        var res  = await client.GetStringAsync(url);
        using var doc = JsonDocument.Parse(res);

        var results = new List<CategorySuggestion>();
        if (!doc.RootElement.TryGetProperty("categorySuggestions", out var arr)) return results;

        foreach (var item in arr.EnumerateArray().Take(12))
        {
            if (!item.TryGetProperty("category", out var cat)) continue;
            var id   = Str(cat, "categoryId");
            var name = Str(cat, "categoryName");
            if (string.IsNullOrEmpty(id)) continue;

            var breadcrumb = name;
            if (item.TryGetProperty("categoryTreeNodeAncestors", out var ancs))
            {
                var parts = ancs.EnumerateArray()
                    .Select(a => Str(a, "categoryName"))
                    .Where(s => !string.IsNullOrEmpty(s))
                    .ToList();
                if (parts.Count > 0) breadcrumb = string.Join(" › ", parts) + " › " + name;
            }

            results.Add(new CategorySuggestion(id, name, breadcrumb));
        }
        return results;
    }

    public async Task<List<CategorySuggestion>> GetCategoryChildrenAsync(string categoryId)
    {
        var token = await GetTaxonomyTokenAsync();
        var client = httpClientFactory.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);

        if (_categoryTreeId == null)
        {
            var treeRes  = await client.GetStringAsync($"{BaseUrl}/commerce/taxonomy/v1/get_default_category_tree_id?marketplace_id=EBAY_US");
            using var td = JsonDocument.Parse(treeRes);
            _categoryTreeId = td.RootElement.TryGetProperty("categoryTreeId", out var v) ? v.GetString() ?? "0" : "0";
        }

        var url = string.IsNullOrWhiteSpace(categoryId) || categoryId == "0"
            ? $"{BaseUrl}/commerce/taxonomy/v1/category_tree/{_categoryTreeId}"
            : $"{BaseUrl}/commerce/taxonomy/v1/category_tree/{_categoryTreeId}/get_category_subtree?category_id={Uri.EscapeDataString(categoryId)}";

        var res = await client.GetStringAsync(url);
        using var doc = JsonDocument.Parse(res);

        var results = new List<CategorySuggestion>();

        // Navigate to the right node
        JsonElement root;
        if (string.IsNullOrWhiteSpace(categoryId) || categoryId == "0")
            root = doc.RootElement.TryGetProperty("rootCategoryNode", out var r) ? r : doc.RootElement;
        else
            root = doc.RootElement.TryGetProperty("categorySubtreeNode", out var s) ? s : doc.RootElement;

        if (!root.TryGetProperty("childCategoryTreeNodes", out var children)) return results;

        foreach (var child in children.EnumerateArray())
        {
            if (!child.TryGetProperty("category", out var cat)) continue;
            var id   = Str(cat, "categoryId");
            var name = Str(cat, "categoryName");
            if (string.IsNullOrEmpty(id)) continue;
            var isLeaf = child.TryGetProperty("leafCategoryTreeNode", out var lf) && lf.GetBoolean();
            results.Add(new CategorySuggestion(id, name, isLeaf ? "leaf" : "parent"));
        }
        return results;
    }

    // ── Item Aspects (what the category actually requires) ────────────────────
    //
    // The one eBay call that turns "publish and find out" into "know before you press it".
    // get_item_aspects_for_category returns, per category, which Item Specifics are required,
    // which are the ones buyers filter on, and — the part that makes autofill possible — the
    // exact list of values eBay will accept for each.
    //
    // Cached in memory: a category's aspect definitions change on the order of months, and a
    // seller listing a dozen items in one category would otherwise repeat the same call a dozen
    // times. Entries expire after 12 hours so a mid-session eBay change still lands the same day.

    private readonly Dictionary<string, (DateTime FetchedUtc, List<CategoryAspect> Aspects)> _aspectCache = new();
    private static readonly TimeSpan AspectCacheTtl = TimeSpan.FromHours(12);
    private readonly SemaphoreSlim _aspectLock = new(1, 1);

    public async Task<List<CategoryAspect>> GetCategoryAspectsAsync(string categoryId)
    {
        categoryId = (categoryId ?? "").Trim();
        if (string.IsNullOrEmpty(categoryId)) return [];

        await _aspectLock.WaitAsync();
        try
        {
            if (_aspectCache.TryGetValue(categoryId, out var hit) &&
                DateTime.UtcNow - hit.FetchedUtc < AspectCacheTtl)
                return hit.Aspects;
        }
        finally { _aspectLock.Release(); }

        var token = await GetTaxonomyTokenAsync();
        var client = httpClientFactory.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);

        if (_categoryTreeId == null)
        {
            var treeRes  = await client.GetStringAsync($"{BaseUrl}/commerce/taxonomy/v1/get_default_category_tree_id?marketplace_id=EBAY_US");
            using var td = JsonDocument.Parse(treeRes);
            _categoryTreeId = td.RootElement.TryGetProperty("categoryTreeId", out var v) ? v.GetString() ?? "0" : "0";
        }

        var url = $"{BaseUrl}/commerce/taxonomy/v1/category_tree/{_categoryTreeId}" +
                  $"/get_item_aspects_for_category?category_id={Uri.EscapeDataString(categoryId)}";

        var res  = await client.GetAsync(url);
        var body = await res.Content.ReadAsStringAsync();
        if (!res.IsSuccessStatusCode)
        {
            log.Add("Warning", $"Category aspects HTTP {(int)res.StatusCode}",
                $"Category {categoryId}: {body[..Math.Min(300, body.Length)]}");
            throw new InvalidOperationException(DescribeAspectFailure(body, (int)res.StatusCode, categoryId));
        }

        var aspects = ParseAspects(body);

        await _aspectLock.WaitAsync();
        try { _aspectCache[categoryId] = (DateTime.UtcNow, aspects); }
        finally { _aspectLock.Release(); }

        log.Add("Info", "Category aspects loaded",
            $"Category {categoryId}: {aspects.Count} aspects, {aspects.Count(a => a.Required)} required");
        return aspects;
    }

    // Turn eBay's error body into something the seller can act on.
    //
    // The one that actually happens: picking a parent category out of the Browse tree returns
    // errorId 62009, "must be a leaf category" — and eBay refuses the *publish* for the same
    // reason, so this is a real listing blocker showing up early rather than a lookup nicety.
    // Reporting it as "HTTP 400" would waste that.
    public static string DescribeAspectFailure(string body, int statusCode, string categoryId)
    {
        try
        {
            using var doc = JsonDocument.Parse(body);
            if (doc.RootElement.TryGetProperty("errors", out var errs) &&
                errs.ValueKind == JsonValueKind.Array && errs.GetArrayLength() > 0)
            {
                var first = errs[0];
                var msg = Str(first, "message");
                var id  = first.TryGetProperty("errorId", out var e) && e.ValueKind == JsonValueKind.Number
                    ? e.GetInt32() : 0;

                if (id == 62009 || msg.Contains("leaf", StringComparison.OrdinalIgnoreCase))
                    return $"Category {categoryId} is a parent category. eBay only lists items in the " +
                           "most specific category, so pick one further down the tree — that also " +
                           "decides which Item Specifics are required.";

                if (!string.IsNullOrWhiteSpace(msg)) return "eBay: " + msg;
            }
        }
        catch (JsonException) { /* fall through to the status-code message */ }

        return statusCode == 401 || statusCode == 403
            ? "eBay rejected the request for this category's Item Specifics — the connection may need renewing."
            : $"eBay returned HTTP {statusCode} for category {categoryId}'s Item Specifics.";
    }

    // Separated from the HTTP call so the response shape is testable without a token.
    public static List<CategoryAspect> ParseAspects(string json)
    {
        var results = new List<CategoryAspect>();
        using var doc = JsonDocument.Parse(json);
        if (!doc.RootElement.TryGetProperty("aspects", out var arr) ||
            arr.ValueKind != JsonValueKind.Array) return results;

        foreach (var a in arr.EnumerateArray())
        {
            var name = Str(a, "localizedAspectName");
            if (string.IsNullOrWhiteSpace(name)) continue;

            var aspect = new CategoryAspect { Name = name };

            if (a.TryGetProperty("aspectConstraint", out var c))
            {
                aspect.Required      = c.TryGetProperty("aspectRequired", out var r) &&
                                       r.ValueKind == JsonValueKind.True;
                aspect.Recommended   = string.Equals(Str(c, "aspectUsage"), "RECOMMENDED",
                                                     StringComparison.OrdinalIgnoreCase);
                aspect.SelectionOnly = string.Equals(Str(c, "aspectMode"), "SELECTION_ONLY",
                                                     StringComparison.OrdinalIgnoreCase);
                aspect.MultiSelect   = Str(c, "itemToAspectCardinality")
                                          .Contains("MULTI", StringComparison.OrdinalIgnoreCase);

                if (c.TryGetProperty("aspectMaxLength", out var ml) &&
                    ml.ValueKind == JsonValueKind.Number)
                    aspect.MaxLength = ml.GetInt32();

                // Only a SELECTION_ONLY list is authoritative. For a FREE_TEXT aspect eBay ships
                // the popular values as *suggestions*, and treating that sample as the whole set
                // would have the app rejecting a seller's perfectly valid value — inventing a
                // problem eBay doesn't have.
                aspect.ValuesAreComplete = aspect.SelectionOnly;
            }

            if (a.TryGetProperty("aspectValues", out var vals) && vals.ValueKind == JsonValueKind.Array)
            {
                foreach (var v in vals.EnumerateArray())
                {
                    var lv = Str(v, "localizedValue");
                    if (!string.IsNullOrWhiteSpace(lv)) aspect.Values.Add(lv);
                }
            }

            // SELECTION_ONLY with no published values is not something the app can validate
            // against, so treat it as free text rather than rejecting everything.
            if (aspect.Values.Count == 0) aspect.SelectionOnly = false;

            results.Add(aspect);
        }

        // Required first, then the ones buyers filter on, then the rest — the order the seller
        // should work through them, decided once here rather than in the UI.
        return results
            .OrderByDescending(a => a.Required)
            .ThenByDescending(a => a.Recommended)
            .ThenBy(a => a.Name, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    // ── Merchant Inventory Location ──────────────────────────────────────────

    private const string DefaultLocationKey = "INGMainLocation";

    private async Task<string?> GetOrCreateInventoryLocationAsync(HttpClient client, string postalCode, string country)
    {
        country    = string.IsNullOrWhiteSpace(country) ? "US" : country;
        postalCode = postalCode?.Trim() ?? "";

        // Try to fetch existing locations
        var getRes  = await client.GetAsync($"{BaseUrl}/sell/inventory/v1/location");
        var getBody = await getRes.Content.ReadAsStringAsync();
        log.Add(getRes.IsSuccessStatusCode ? "Info" : "Warning",
            $"Inventory location GET HTTP {(int)getRes.StatusCode}",
            getBody[..Math.Min(300, getBody.Length)]);

        if (getRes.IsSuccessStatusCode)
        {
            try
            {
                using var getDoc = JsonDocument.Parse(getBody);
                if (getDoc.RootElement.TryGetProperty("locations", out var locs) && locs.GetArrayLength() > 0)
                {
                    var key = locs[0].TryGetProperty("merchantLocationKey", out var k) ? k.GetString() : null;
                    if (!string.IsNullOrEmpty(key))
                    {
                        log.Add("Info", "Using existing merchant location", key!);
                        return key;
                    }
                }
            }
            catch (Exception ex) { log.Add("Warning", "Location parse error", ex.Message); }
        }

        // Create a new default location
        var createPayload = new
        {
            location = new
            {
                address = new
                {
                    country,
                    postalCode = string.IsNullOrEmpty(postalCode) ? null : postalCode
                }
            },
            locationType           = "WAREHOUSE",
            merchantLocationStatus = "ENABLED",
            name                   = "ING AutoLister Location"
        };

        var content   = new StringContent(JsonSerializer.Serialize(createPayload, _json), Encoding.UTF8, "application/json");
        var createRes  = await client.PostAsync(
            $"{BaseUrl}/sell/inventory/v1/location/{Uri.EscapeDataString(DefaultLocationKey)}", content);
        var createBody = await createRes.Content.ReadAsStringAsync();
        log.Add(createRes.IsSuccessStatusCode ? "Info" : "Warning",
            $"Create merchant location HTTP {(int)createRes.StatusCode}",
            createBody[..Math.Min(300, createBody.Length)]);

        // 200/201 = created, 409 = already exists — both are usable
        if (createRes.IsSuccessStatusCode ||
            createRes.StatusCode == System.Net.HttpStatusCode.Conflict ||
            (int)createRes.StatusCode == 409)
            return DefaultLocationKey;

        return null;
    }

    // ── eBay Picture Services (EPS) upload ───────────────────────────────────

    public async Task<string> UploadPictureToEpsAsync(string imageBase64, string mimeType)
    {
        var token      = await GetOrRefreshTokenAsync();
        var imageBytes = Convert.FromBase64String(imageBase64);
        var imgMime    = string.IsNullOrWhiteSpace(mimeType) ? "image/jpeg" : mimeType;
        var ext        = imgMime.Split('/').Last() is var sub && sub == "jpeg" ? "jpg" : sub;

        // Media API createImageFromFile. eBay decommissioned the Trading call this used to make
        // (UploadSiteHostedPictures) on 2026-09-30, and it now answers 404 "Resource not found".
        var host = creds.Get().EbaySandbox ? "https://apim.sandbox.ebay.com" : "https://apim.ebay.com";

        var imagePart = new ByteArrayContent(imageBytes);
        imagePart.Headers.ContentType = MediaTypeHeaderValue.Parse(imgMime);
        using var form = new MultipartFormDataContent { { imagePart, "image", $"item.{ext}" } };

        var client = httpClientFactory.CreateClient();
        using var request = new HttpRequestMessage(HttpMethod.Post,
            $"{host}/commerce/media/v1_beta/image/create_image_from_file") { Content = form };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);

        using var response = await client.SendAsync(request);
        var responseBody   = await response.Content.ReadAsStringAsync();

        log.Add(response.IsSuccessStatusCode ? "Info" : "Warning",
            $"createImageFromFile HTTP {(int)response.StatusCode}",
            responseBody[..Math.Min(400, responseBody.Length)]);

        if (!response.IsSuccessStatusCode)
            throw new Exception($"eBay picture upload failed (HTTP {(int)response.StatusCode}): {responseBody}");

        // The URL is in the 201 body; if eBay sends only the Location header, ask getImage for it.
        var pictureUrl = ImageUrlFrom(responseBody);
        if (pictureUrl.Length == 0 && response.Headers.Location is { } location)
        {
            using var get = new HttpRequestMessage(HttpMethod.Get, location);
            get.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            using var got = await client.SendAsync(get);
            if (got.IsSuccessStatusCode) pictureUrl = ImageUrlFrom(await got.Content.ReadAsStringAsync());
        }

        if (pictureUrl.Length == 0)
            throw new Exception("eBay did not return a picture URL in the response.");

        return pictureUrl;
    }

    private static string ImageUrlFrom(string json)
    {
        if (string.IsNullOrWhiteSpace(json)) return "";
        using var doc = JsonDocument.Parse(json);
        return doc.RootElement.TryGetProperty("imageUrl", out var u) ? u.GetString() ?? "" : "";
    }

    // Extracts a string from an XML element by local name within a parent
    private static string Xstr(XElement parent, string localName) =>
        parent.Element(EbayNs + localName)?.Value ?? "";

    // ── Buying as a buyer: bids, Buy It Now, Best Offer — all one Trading API call, PlaceOffer ──
    //
    // The sniper's bid, and Auto-Buy's purchase and offer, are the same call with a different
    // <Action>. What differs is what eBay's acceptance MEANS, and the result says so instead of
    // leaving the caller to guess: a Purchase is a commitment to pay (not a payment - the Trading
    // API cannot pay), a Bid stands only until someone outbids it, an Offer is a proposal.
    // Nothing here decides whether to spend; that judgement and every cap live in AutoBuyService.

    /// <summary>What PlaceOffer came back with, read for the caller.</summary>
    /// <param name="Committed">Action=Purchase accepted: the buyer now owes payment on eBay.</param>
    /// <param name="HighBidder">Action=Bid accepted and the max bid is currently the high bid.</param>
    /// <param name="Link">Where to finish the job on eBay (pay, or watch the bid).</param>
    /// <param name="NotEnabled">eBay refused the CALL, not the listing: this application is not
    /// allowed to place offers. Every further attempt would fail identically.</param>
    public sealed record EbayOfferResult(
        bool Ok, string Detail, bool Committed = false, bool HighBidder = false,
        string TransactionId = "", string Link = "", bool NotEnabled = false);

    private const string EbayPurchasesUrl = "https://www.ebay.com/mye/myebay/purchase";
    private const string EbayBidsUrl = "https://www.ebay.com/mye/myebay/bids-offers";

    /// <summary>Places a maximum bid on an auction (the sniper, and Auto-Buy's auction mode).</summary>
    public Task<EbayOfferResult> PlaceMaxBidAsync(string itemId, decimal maxBid) =>
        PlaceBuyerOfferAsync(itemId, "Bid", maxBid, 1, "Bid");

    /// <summary>
    /// Buys a fixed-price listing now. <paramref name="itemPrice"/> is the price the buyer saw and
    /// agreed to; sending it as the amount means a seller who raised the price between the search
    /// and the buy gets a refusal, not a sale at the new number.
    /// </summary>
    public Task<EbayOfferResult> PlaceBuyItNowAsync(string itemId, decimal itemPrice, int quantity = 1) =>
        PlaceBuyerOfferAsync(itemId, "Purchase", itemPrice, quantity, "Buy It Now");

    /// <summary>
    /// Sends a Best Offer at <paramref name="offerPrice"/> on a listing that takes offers. Refused
    /// with eBay's message when the listing has no Best Offer, or the amount is below the seller's
    /// auto-decline floor.
    /// </summary>
    public Task<EbayOfferResult> PlaceBestOfferAsync(string itemId, decimal offerPrice, int quantity = 1) =>
        PlaceBuyerOfferAsync(itemId, "Offer", offerPrice, quantity, "Best Offer");

    private async Task<EbayOfferResult> PlaceBuyerOfferAsync(string itemId, string action, decimal amount, int quantity, string what)
    {
        var token  = await GetOrRefreshTokenAsync();
        var c      = creds.Get();
        var client = httpClientFactory.CreateClient();
        var ip     = await EndUserIpAsync();

        // The OAuth token goes in the IAF header, the same as every other Trading call in this
        // file; the <eBayAuthToken> element is for the old Auth'n'Auth tokens and is left out.
        // <EndUserIP> is required by PlaceOffer; without it the call is refused before anything else.
        var body = $"""
            <?xml version="1.0" encoding="utf-8"?>
            <PlaceOfferRequest xmlns="urn:ebay:apis:eBLBaseComponents">
              <EndUserIP>{ip}</EndUserIP>
              <ItemID>{itemId}</ItemID>
              <Offer>
                <Action>{action}</Action>
                <MaxBid currencyID="USD">{amount.ToString("F2", System.Globalization.CultureInfo.InvariantCulture)}</MaxBid>
                <Quantity>{Math.Max(1, quantity)}</Quantity>
              </Offer>
            </PlaceOfferRequest>
            """;

        var req = new HttpRequestMessage(HttpMethod.Post, TradingEndpoint)
        {
            Content = new StringContent(body, System.Text.Encoding.UTF8, "text/xml")
        };
        req.Headers.Add("X-EBAY-API-SITEID", "0");
        req.Headers.Add("X-EBAY-API-COMPATIBILITY-LEVEL", "967");
        req.Headers.Add("X-EBAY-API-CALL-NAME", "PlaceOffer");
        req.Headers.Add("X-EBAY-API-APP-NAME", c.EbayClientId ?? "");
        req.Headers.Add("X-EBAY-API-DEV-NAME", c.EbayDevId ?? "");
        req.Headers.Add("X-EBAY-API-CERT-NAME", c.EbayClientSecret ?? "");
        req.Headers.Add("X-EBAY-API-IAF-TOKEN", token);

        var resp = await client.SendAsync(req);
        var xml  = await resp.Content.ReadAsStringAsync();
        XElement root;
        try { root = XElement.Parse(xml); }
        catch (Exception)
        {
            return new EbayOfferResult(false, $"{what} failed: eBay returned HTTP {(int)resp.StatusCode} with no readable response.");
        }

        var ack = root.Element(EbayNs + "Ack")?.Value ?? "";
        if (ack != "Success" && ack != "Warning")
        {
            var msg = root.Descendants(EbayNs + "LongMessage").FirstOrDefault()?.Value
                   ?? root.Descendants(EbayNs + "ShortMessage").FirstOrDefault()?.Value
                   ?? $"{what} failed";
            return new EbayOfferResult(false, msg, NotEnabled: IsCallNotEnabled(msg));
        }

        var status   = root.Element(EbayNs + "SellingStatus");
        var current  = decimal.TryParse(status?.Element(EbayNs + "CurrentPrice")?.Value,
                           System.Globalization.NumberStyles.Any, System.Globalization.CultureInfo.InvariantCulture, out var cp) ? cp : (decimal?)null;
        var transaction = root.Element(EbayNs + "TransactionID")?.Value
                       ?? root.Element(EbayNs + "OrderLineItemID")?.Value ?? "";

        return action switch
        {
            "Purchase" => new EbayOfferResult(true,
                $"Committed on eBay{(transaction.Length > 0 ? $" (transaction {transaction})" : "")}. Payment is still owed.",
                Committed: true, TransactionId: transaction, Link: EbayPurchasesUrl),
            // A bid is the high bid while the price eBay reports back is at or under the max. The
            // moment it is above, somebody else's max was higher and this bid changed nothing.
            "Bid" => current is { } price && price > amount
                ? new EbayOfferResult(true, $"Outbid: the auction already stands at {price:C2}.", HighBidder: false, Link: EbayBidsUrl)
                : new EbayOfferResult(true, current is { } p2 ? $"High bidder; current price {p2:C2}." : "Bid accepted.", HighBidder: true, Link: EbayBidsUrl),
            _ => new EbayOfferResult(true, "Offer sent to the seller.", Link: EbayBidsUrl),
        };
    }

    /// <summary>
    /// eBay's wording when the keyset is not approved for PlaceOffer. It is an application-level
    /// refusal: the same for every listing, so the caller pauses the rule instead of retrying.
    /// </summary>
    private static bool IsCallNotEnabled(string message)
    {
        var m = message.ToLowerInvariant();
        return m.Contains("not enabled") || m.Contains("not authorized") || m.Contains("not allowed")
            || m.Contains("not permitted") || m.Contains("approval") || m.Contains("approved")
            || (m.Contains("application") && m.Contains("access"));
    }

    private string? _endUserIp;

    /// <summary>
    /// The address PlaceOffer wants in <c>EndUserIP</c>: the buyer's public address when it can be
    /// learned in a couple of seconds, else the machine's own. Cached for the process; it is not
    /// worth a network round trip per bid.
    /// </summary>
    private async Task<string> EndUserIpAsync()
    {
        if (_endUserIp is { Length: > 0 }) return _endUserIp;
        try
        {
            var client = httpClientFactory.CreateClient();
            client.Timeout = TimeSpan.FromSeconds(3);
            var text = (await client.GetStringAsync("https://api.ipify.org")).Trim();
            if (System.Net.IPAddress.TryParse(text, out var parsed) && parsed.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork)
                return _endUserIp = text;
        }
        catch (Exception) { /* offline, blocked, or slow: fall through to the local address */ }

        try
        {
            var local = System.Net.Dns.GetHostAddresses(System.Net.Dns.GetHostName())
                .FirstOrDefault(a => a.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork && !System.Net.IPAddress.IsLoopback(a));
            if (local is not null) return _endUserIp = local.ToString();
        }
        catch (Exception) { /* no resolvable host name */ }
        return _endUserIp = "127.0.0.1";
    }

    // ── Recovering lost sales: unsold listings, relisting, Second Chance Offers ──────────────
    //
    // All four of these live on the Trading API and nowhere else. eBay's modern Sell APIs have no
    // concept of an ended-unsold listing, no relist call, and no Second Chance Offer at all — the
    // whole "recover the sale that got away" surface is XML-only, which is a large part of why so
    // few tools touch it.

    /// <summary>
    /// One Trading API call. Returns the response root, or throws with eBay's own sentence in it.
    /// </summary>
    private async Task<XElement> SendTradingAsync(string callName, string innerXml)
    {
        var token  = await GetOrRefreshTokenAsync();
        var c      = creds.Get();
        var client = httpClientFactory.CreateClient();

        var body = $"""
            <?xml version="1.0" encoding="utf-8"?>
            <{callName}Request xmlns="urn:ebay:apis:eBLBaseComponents">
              <RequesterCredentials><eBayAuthToken>{token}</eBayAuthToken></RequesterCredentials>
            {innerXml}
            </{callName}Request>
            """;

        var request = new HttpRequestMessage(HttpMethod.Post, TradingEndpoint)
        {
            Content = new StringContent(body, Encoding.UTF8, "text/xml")
        };
        request.Headers.Add("X-EBAY-API-SITEID", "0");
        request.Headers.Add("X-EBAY-API-COMPATIBILITY-LEVEL", "967");
        request.Headers.Add("X-EBAY-API-CALL-NAME", callName);
        request.Headers.Add("X-EBAY-API-APP-NAME",  c.EbayClientId ?? "");
        request.Headers.Add("X-EBAY-API-DEV-NAME",  c.EbayDevId ?? "");
        request.Headers.Add("X-EBAY-API-CERT-NAME", c.EbayClientSecret ?? "");
        request.Headers.Add("X-EBAY-API-IAF-TOKEN", token);

        var response = await client.SendAsync(request);
        var xml = await response.Content.ReadAsStringAsync();

        if (!response.IsSuccessStatusCode)
        {
            log.Add("Warning", $"{callName} HTTP {(int)response.StatusCode}", xml[..Math.Min(500, xml.Length)]);
            throw new Exception($"eBay returned HTTP {(int)response.StatusCode} for {callName}.");
        }

        var root = XElement.Parse(xml);
        var ack = root.Element(EbayNs + "Ack")?.Value ?? "";

        if (ack is "Failure" or "PartialFailure")
        {
            var errors = root.Descendants(EbayNs + "Errors")
                .Where(e => (e.Element(EbayNs + "SeverityCode")?.Value ?? "") == "Error")
                .ToList();

            if (errors.Count > 0)
            {
                var message = string.Join("; ", errors.Select(e =>
                    e.Element(EbayNs + "LongMessage")?.Value
                    ?? e.Element(EbayNs + "ShortMessage")?.Value
                    ?? "eBay reported an error with no message."));

                log.Add("Warning", $"{callName} Ack={ack}", message);

                if (message.Contains("insufficient permission", StringComparison.OrdinalIgnoreCase)
                    || message.Contains("not permitted", StringComparison.OrdinalIgnoreCase)
                    || errors.Any(e => (e.Element(EbayNs + "ErrorCode")?.Value ?? "") is "21916884" or "931" or "932"))
                    throw new EbayPermissionException(
                        "Your saved eBay connection doesn't cover this action. Click \"Log into eBay\" to reconnect — "
                        + "that grants it, and nothing else changes.");

                // PartialFailure with errors still means this call did not do what was asked.
                throw new Exception(message);
            }
        }

        return root;
    }

    /// <summary>
    /// The seller's listings that ended in the last <paramref name="lookbackDays"/> days without
    /// selling. eBay caps the unsold list at 60 days.
    /// </summary>
    public async Task<List<EbayEndedListing>> GetUnsoldListingsAsync(int lookbackDays = 45)
    {
        var days = Math.Clamp(lookbackDays, 1, 60);
        var results = new List<EbayEndedListing>();
        var pageNumber = 1;

        while (pageNumber <= 20)
        {
            var root = await SendTradingAsync("GetMyeBaySelling", $"""
                  <UnsoldList>
                    <Include>true</Include>
                    <DurationInDays>{days}</DurationInDays>
                    <Pagination>
                      <EntriesPerPage>200</EntriesPerPage>
                      <PageNumber>{pageNumber}</PageNumber>
                    </Pagination>
                  </UnsoldList>
                """);

            var unsold = root.Elements(EbayNs + "UnsoldList").FirstOrDefault();
            var items = unsold?.Descendants(EbayNs + "Item").ToList() ?? [];
            foreach (var item in items)
            {
                var parsed = ParseEndedListing(item);
                if (!string.IsNullOrWhiteSpace(parsed.ListingId)) results.Add(parsed);
            }

            var pagination = unsold?.Descendants(EbayNs + "PaginationResult").FirstOrDefault();
            var totalPages = 1;
            int.TryParse(pagination?.Element(EbayNs + "TotalNumberOfPages")?.Value, out totalPages);
            if (items.Count == 0 || pageNumber >= Math.Max(1, totalPages)) break;
            pageNumber++;
        }

        log.Add("Info", $"eBay unsold list: {results.Count} ended listing(s) in the last {days} days",
            $"{results.Count(r => r.IsAuction)} auction(s), {results.Count(r => !string.IsNullOrWhiteSpace(r.RelistedItemId))} already relisted");
        return results;
    }

    // Read defensively throughout. GetMyeBaySelling's unsold entries vary by account and by
    // listing type — watcher and view counts in particular are present on some and absent on
    // others, and "eBay didn't say" leads to a different recommendation than "nobody looked".
    private static EbayEndedListing ParseEndedListing(XElement item)
    {
        var details = item.Element(EbayNs + "ListingDetails");
        var selling = item.Element(EbayNs + "SellingStatus");
        var category = item.Element(EbayNs + "PrimaryCategory");

        decimal? Dec(XElement? parent, string name)
        {
            var text = parent?.Descendants(EbayNs + name).FirstOrDefault()?.Value;
            return decimal.TryParse(text, System.Globalization.NumberStyles.Any,
                System.Globalization.CultureInfo.InvariantCulture, out var value) ? value : null;
        }

        int? Int(XElement? parent, string name)
        {
            var text = parent?.Descendants(EbayNs + name).FirstOrDefault()?.Value;
            return int.TryParse(text, out var value) ? value : null;
        }

        DateTime? Time(string name)
        {
            var text = details?.Element(EbayNs + name)?.Value;
            return DateTime.TryParse(text, System.Globalization.CultureInfo.InvariantCulture,
                System.Globalization.DateTimeStyles.AdjustToUniversal | System.Globalization.DateTimeStyles.AssumeUniversal,
                out var parsed) ? parsed : null;
        }

        var bidCount = Int(selling, "BidCount") ?? 0;
        var currentPrice = Dec(selling, "CurrentPrice");

        // On an auction, CurrentPrice is the top bid rather than the ask, so the two are kept
        // apart: the ask is what the seller wanted, the bid is what somebody actually offered.
        var ask = Dec(item, "StartPrice") ?? Dec(item, "BuyItNowPrice") ?? currentPrice ?? 0m;

        var startTime = Time("StartTime");
        var endTime   = Time("EndTime");

        // StartTime only means "when this listing went up" on a fixed-duration listing. A Good Til
        // Cancelled listing renews itself every cycle and reports the START OF THE LAST CYCLE, so
        // subtracting it from the end date measures the renewal, not the listing — the seller's own
        // unsold list returned exactly that, a GTC listing that had been up for months reporting a
        // start date hours before it ended. Rendering that as "ran 0 days" would be a falsehood, so
        // the start date is dropped and the age reported as unknown, as a missing one would be.
        var durationText = item.Element(EbayNs + "ListingDuration")?.Value ?? "";
        var bookedDays = durationText.StartsWith("Days_", StringComparison.OrdinalIgnoreCase)
                         && int.TryParse(durationText[5..], out var parsedDays) ? parsedDays : 0;
        if (bookedDays <= 0) startTime = null;

        // eBay's unsold list carries no "the seller pulled this" flag, so it is derived: a listing
        // that ran meaningfully less than the duration it was booked for was ended early. Only a
        // fixed-duration listing can be asked this — a GTC listing has no scheduled end to fall
        // short of, and is left alone rather than guessed at, because an item wrongly labelled
        // "you ended this yourself" is dropped from the lost-sales total it belongs in.
        var endedByUser = bookedDays > 0 && startTime is DateTime s && endTime is DateTime e
                          && (e - s).TotalDays < bookedDays - 0.5;

        var quantity = Int(item, "Quantity") ?? 1;
        var quantitySold = Int(selling, "QuantitySold") ?? 0;

        return new EbayEndedListing
        {
            ListingId = item.Element(EbayNs + "ItemID")?.Value ?? "",
            Sku = item.Element(EbayNs + "SKU")?.Value ?? "",
            Title = item.Element(EbayNs + "Title")?.Value ?? "",
            Condition = item.Descendants(EbayNs + "ConditionDisplayName").FirstOrDefault()?.Value ?? "",
            Category = category?.Element(EbayNs + "CategoryName")?.Value ?? "",
            CategoryId = category?.Element(EbayNs + "CategoryID")?.Value ?? "",
            ThumbnailUrl = item.Descendants(EbayNs + "GalleryURL").FirstOrDefault()?.Value ?? "",
            ListingUrl = details?.Element(EbayNs + "ViewItemURL")?.Value ?? "",
            ListingType = item.Element(EbayNs + "ListingType")?.Value ?? "",
            Price = ask,
            Quantity = quantity,
            QuantityUnsold = Math.Max(1, quantity - quantitySold),
            StartTimeUtc = startTime,
            EndTimeUtc = endTime,
            WatchCount = Int(item, "WatchCount"),
            HitCount = Int(item, "HitCount"),
            BidCount = bidCount,
            HighBid = bidCount > 0 ? currentPrice : null,
            RelistedItemId = details?.Element(EbayNs + "RelistedItemID")?.Value ?? "",
            EndedByUser = endedByUser,
        };
    }

    /// <summary>
    /// The bidders who lost an ended auction and are still eligible for a Second Chance Offer.
    /// </summary>
    /// <remarks>
    /// eBay decides eligibility, not this app: <c>ViewSecondChanceEligibleBidders</c> returns only
    /// the bidders it will actually carry an offer to. Bidder IDs come back masked on some
    /// responses, which the analyzer treats as "cannot be offered to" rather than guessing.
    /// </remarks>
    public async Task<List<(string UserId, decimal? MaxBid, int Quantity)>> GetSecondChanceBiddersAsync(string itemId)
    {
        var root = await SendTradingAsync("GetAllBidders", $"""
              <ItemID>{itemId}</ItemID>
              <CallMode>ViewSecondChanceEligibleBidders</CallMode>
            """);

        var bidders = new List<(string, decimal?, int)>();
        foreach (var offer in root.Descendants(EbayNs + "Offer"))
        {
            var userId = offer.Element(EbayNs + "User")?.Element(EbayNs + "UserID")?.Value ?? "";
            var bidText = offer.Element(EbayNs + "MaxBid")?.Value;
            decimal? maxBid = decimal.TryParse(bidText, System.Globalization.NumberStyles.Any,
                System.Globalization.CultureInfo.InvariantCulture, out var bid) ? bid : null;
            int.TryParse(offer.Element(EbayNs + "Quantity")?.Value, out var qty);
            bidders.Add((userId, maxBid, Math.Max(1, qty)));
        }

        // eBay can list the same bidder more than once (one entry per bid). The offer goes to a
        // person, not to a bid, so they are collapsed on their highest.
        var deduped = bidders
            .Where(b => !string.IsNullOrWhiteSpace(b.Item1))
            .GroupBy(b => b.Item1, StringComparer.OrdinalIgnoreCase)
            .Select(g => (UserId: g.Key, MaxBid: g.Max(x => x.Item2), Quantity: g.Max(x => x.Item3)))
            .OrderByDescending(b => b.MaxBid ?? 0m)
            .ToList();

        log.Add("Info", $"Second-chance bidders on item {itemId}: {deduped.Count}", "");
        return deduped;
    }

    /// <summary>
    /// Puts an ended listing back on eBay, optionally at a new price. Returns the new item ID and
    /// what eBay charged to list it.
    /// </summary>
    /// <remarks>
    /// Auctions and fixed-price listings take different calls with the same payload shape. Only the
    /// price and quantity are overridden — every other field (photos, description, item specifics,
    /// business policies) is carried over by eBay from the original listing, which is precisely
    /// what makes relisting the cheapest action in the app.
    /// </remarks>
    /// <summary>
    /// Ends a fixed-price listing because the item is no longer available (Trading API
    /// EndFixedPriceItem, EndingReason NotAvailable). Used by the eBay and Amazon stock sync when
    /// the last unit sold on Amazon. Throws when eBay refuses.
    /// </summary>
    public async Task EndFixedPriceItemAsync(string itemId)
    {
        await SendTradingAsync("EndFixedPriceItem",
            $"  <ItemID>{Xe(itemId)}</ItemID>\n  <EndingReason>NotAvailable</EndingReason>");
        log.Add("Info", "eBay listing ended (EndFixedPriceItem)", $"Item {itemId}: no longer available");
    }

    public async Task<(string NewItemId, decimal? InsertionFee)> RelistListingAsync(
        string itemId, decimal? newPrice, int quantity, bool isAuction)
    {
        var call = isAuction ? "RelistItem" : "RelistFixedPriceItem";
        var fields = new StringBuilder();
        fields.Append($"    <ItemID>{itemId}</ItemID>\n");
        if (newPrice is decimal price && price > 0m)
            fields.Append($"    <StartPrice currencyID=\"USD\">{price.ToString("F2", System.Globalization.CultureInfo.InvariantCulture)}</StartPrice>\n");
        if (quantity > 1)
            fields.Append($"    <Quantity>{quantity}</Quantity>\n");

        var root = await SendTradingAsync(call, $"  <Item>\n{fields}  </Item>");

        var newItemId = root.Element(EbayNs + "ItemID")?.Value ?? "";
        if (string.IsNullOrWhiteSpace(newItemId))
            throw new Exception("eBay accepted the relist but returned no new item ID.");

        // eBay itemises the listing fees; the insertion fee is the one the seller is actually
        // charged to put it back up, and it is reported rather than buried.
        decimal? insertionFee = null;
        foreach (var fee in root.Descendants(EbayNs + "Fee"))
        {
            if ((fee.Element(EbayNs + "Name")?.Value ?? "") != "InsertionFee") continue;
            if (decimal.TryParse(fee.Element(EbayNs + "Fee")?.Value, System.Globalization.NumberStyles.Any,
                    System.Globalization.CultureInfo.InvariantCulture, out var amount))
                insertionFee = amount;
            break;
        }

        log.Add("Info", $"Relisted {itemId} as {newItemId}",
            $"{call}{(newPrice is decimal p ? $" at ${p:0.00}" : " at the original price")}"
            + (insertionFee is decimal f ? $"; insertion fee ${f:0.00}" : ""));

        return (newItemId, insertionFee);
    }

    /// <summary>
    /// Sends a Second Chance Offer to one bidder who lost an ended auction. Returns eBay's item ID
    /// for the offer.
    /// </summary>
    public async Task<string> SendSecondChanceOfferAsync(
        string itemId, string bidderUserId, decimal offerPrice, int durationDays, string? message)
    {
        var duration = durationDays is 1 or 3 or 5 or 7 ? durationDays : 3;
        var sellerMessage = string.IsNullOrWhiteSpace(message)
            ? ""
            : $"  <SellerMessage>{System.Security.SecurityElement.Escape(message.Trim())}</SellerMessage>\n";

        var root = await SendTradingAsync("AddSecondChanceItem", $"""
              <ItemID>{itemId}</ItemID>
              <RecipientBidderUserID>{System.Security.SecurityElement.Escape(bidderUserId)}</RecipientBidderUserID>
              <Duration>Days_{duration}</Duration>
              <BuyItNowPrice currencyID="USD">{offerPrice.ToString("F2", System.Globalization.CultureInfo.InvariantCulture)}</BuyItNowPrice>
            {sellerMessage}
            """);

        var offerItemId = root.Element(EbayNs + "ItemID")?.Value ?? "";
        log.Add("Info", $"Second Chance Offer sent on item {itemId}",
            $"To one bidder at ${offerPrice:0.00} for {duration} day(s); offer item {offerItemId}");
        return offerItemId;
    }
}

// A saved connection that is valid but was granted before this app asked for a permission it now
// needs. Distinct from a failure because the fix is different and specific: reconnect eBay, which
// is one click, rather than "something went wrong".
public sealed class EbayPermissionException(string message) : Exception(message);

public sealed record PublishListingResult(string OfferId, string ListingId, string Sku);
public sealed record SellerHubDraftResult(string DraftId, string SellerHubUrl);

/// <summary>What a revision of a live listing actually changed at eBay.</summary>
/// <param name="Changed">
/// The fields that were sent. The seller is told this verbatim, because "saved" on its own is
/// what let a price-and-quantity-only revision pass for a full edit for so long.
/// </param>
/// <param name="Warnings">eBay's own warnings — it accepted the revision but altered something.</param>
public sealed record EbayReviseResult(string ListingId, IReadOnlyList<string> Changed, IReadOnlyList<string> Warnings);

public sealed record PolicyInfo(string Id, string Name, bool IsDefault = false);
public sealed record CategorySuggestion(string Id, string Name, string Breadcrumb);

public sealed record BusinessPoliciesResult(
    List<PolicyInfo> FulfillmentPolicies,
    List<PolicyInfo> PaymentPolicies,
    List<PolicyInfo> ReturnPolicies,
    string? Error);

public sealed record EbayOAuthRedirectExchangeResult(
    string Token,
    string RefreshToken,
    int ExpiresIn,
    int RefreshTokenExpiresIn,
    string TokenType,
    string Code,
    string State,
    string AcceptedUrl,
    string RedirectUri);

public sealed record EbayTokenExchangeResult(
    string AccessToken,
    string RefreshToken,
    int ExpiresIn,
    int RefreshTokenExpiresIn,
    string TokenType,
    string RedirectUri);

/// <summary>The stored sign-in could not be renewed.</summary>
/// <param name="statusCode">
/// eBay's own status when eBay answered, and null when nothing did — the difference between a
/// refusal to act on and an outage to wait out.
/// </param>
/// <param name="invalidGrant">
/// True only when eBay explicitly revoked the grant, which is the one case where the stored refresh
/// token has been thrown away and a fresh sign-in is genuinely required. Everything else left it
/// in place: see <see cref="EbayRefreshClassifier"/>.
/// </param>
public sealed class EbayTokenRefreshException(int? statusCode, string message, bool invalidGrant = false)
    : Exception(message)
{
    public int? StatusCode { get; } = statusCode;
    public bool InvalidGrant { get; } = invalidGrant;
}

/// <summary>
/// Either a consent URL or the reason there isn't one — never both, and never neither.
/// </summary>
public sealed record EbayAuthUrlResult(string? Url, EbayAuthUrlProblem? Problem, string? Session = null)
{
    public bool Ok => Url is not null;
}

/// <summary>Outcome of <see cref="EbayService.ProbeTokenRefreshAsync"/>. Deliberately carries no
/// token and no response body — it is rendered straight into a diagnostics payload.</summary>
public sealed record EbayRefreshProbeResult(bool Attempted, bool Succeeded, int? HttpStatus, string? Error);
