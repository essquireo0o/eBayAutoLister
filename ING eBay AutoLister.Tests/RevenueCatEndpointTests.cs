using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using ING_eBay_AutoLister.Services;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace ING_eBay_AutoLister.Tests;

/// <summary>
/// The webhook and the status endpoint over real HTTP, behind the app's own auth pipeline: the
/// webhook is reachable without a session or a CSRF token and by nothing but the right header, the
/// status endpoint is reachable only with a session, and the desktop build has neither.
/// </summary>
/// <remarks>
/// A real Kestrel server for the same reason as <see cref="HostedAuthTests"/>: what is being
/// proved is the order of the middleware and which endpoint carries which metadata, and a test of
/// the handler alone would pass with the webhook locked behind the sign-in page.
/// </remarks>
public class RevenueCatEndpointTests
{
    private const string Secret   = "whk-test-0123456789abcdef";
    private const string Email    = "seller@example.com";
    private const string Password = "a-long-enough-password";

    private static readonly DateTimeOffset Start = new(2026, 12, 22, 12, 0, 0, TimeSpan.Zero);

    // ── The header ───────────────────────────────────────────────────────────────────────────

    [Fact]
    public async Task The_webhook_accepts_the_configured_header_with_no_session_and_no_csrf_token()
    {
        await using var server = await StartAsync(hosted: true);
        var userId = await server.JoinAsync(Email, Password);

        // A bare client: no cookie jar, no CSRF token — what RevenueCat's server looks like.
        var response = await server.PostEventAsync(Secret, Body("INITIAL_PURCHASE", userId, Start.AddDays(7)));

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("Applied", (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("outcome").GetString());
        Assert.True(server.Subscriptions!.IsPro(userId));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("whk-test-0123456789abcdee")]
    [InlineData("Bearer not-the-secret")]
    public async Task The_webhook_refuses_a_missing_or_wrong_header_with_401_and_writes_nothing(string? header)
    {
        await using var server = await StartAsync(hosted: true);
        var userId = await server.JoinAsync(Email, Password);

        var response = await server.PostEventAsync(header, Body("INITIAL_PURCHASE", userId, Start.AddDays(7)));

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        Assert.False(server.Subscriptions!.IsPro(userId));
        Assert.Equal(0, server.Subscriptions.CountRows());
    }

    [Fact]
    public async Task A_signed_in_session_is_not_a_substitute_for_the_header()
    {
        // The subscriber's own browser, with a valid session and a valid CSRF token, must not be
        // able to make itself Pro. This is the "never trust the client" case in one request.
        await using var server = await StartAsync(hosted: true);
        var userId = await server.JoinAsync(Email, Password);

        var response = await server.Client.PostAsync(RevenueCat.WebhookPath,
            Json(Body("INITIAL_PURCHASE", userId, Start.AddDays(7))));

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        Assert.False(server.Subscriptions!.IsPro(userId));
    }

    [Fact]
    public async Task With_no_secret_configured_the_webhook_refuses_everything()
    {
        await using var server = await StartAsync(hosted: true, secret: null);
        var userId = await server.JoinAsync(Email, Password);

        Assert.Equal(HttpStatusCode.Unauthorized,
            (await server.PostEventAsync("", Body("INITIAL_PURCHASE", userId, Start.AddDays(7)))).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized,
            (await server.PostEventAsync("anything", Body("INITIAL_PURCHASE", userId, Start.AddDays(7)))).StatusCode);
        Assert.Equal(0, server.Subscriptions!.CountRows());
    }

    [Theory]
    [InlineData("{\"event\":{\"type\":\"TEST\"}}")]
    [InlineData("{\"event\":{\"type\":\"A_TYPE_ADDED_LATER\",\"app_user_id\":\"1\"}}")]
    [InlineData("not json at all")]
    public async Task An_authorised_call_it_cannot_use_is_still_answered_200_so_revenuecat_does_not_retry_forever(string body)
    {
        await using var server = await StartAsync(hosted: true);

        var response = await server.PostEventAsync(Secret, body);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(0, server.Subscriptions!.CountRows());
    }

    [Fact]
    public async Task An_event_for_an_account_that_does_not_exist_is_answered_200_and_writes_nothing()
    {
        await using var server = await StartAsync(hosted: true);

        var response = await server.PostEventAsync(Secret, Body("INITIAL_PURCHASE", 987654, Start.AddDays(7)));

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(0, server.Subscriptions!.CountRows());
    }

    [Fact]
    public async Task The_csrf_pass_is_for_the_webhook_path_alone()
    {
        await using var server = await StartAsync(hosted: true);

        using var bare = new HttpClient { BaseAddress = server.BaseAddress };
        var beside  = await bare.PostAsync(RevenueCat.WebhookPath + "/extra", Json("{}"));
        var signOut = await bare.PostAsync(HostedAuth.SignOutApi, Json("{}"));
        var asGet   = await bare.GetAsync(RevenueCat.WebhookPath);

        Assert.Equal(HttpStatusCode.Forbidden, beside.StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, signOut.StatusCode);
        // Not a route for GET: the closed-by-default policy answers, not the handler.
        Assert.NotEqual(HttpStatusCode.OK, asGet.StatusCode);
    }

    // ── The status the app reads ─────────────────────────────────────────────────────────────

    [Fact]
    public async Task The_status_endpoint_is_closed_to_somebody_who_is_not_signed_in()
    {
        await using var server = await StartAsync(hosted: true);

        using var bare = new HttpClient { BaseAddress = server.BaseAddress };
        var response = await bare.GetAsync(RevenueCat.StatusPath);

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [Fact]
    public async Task A_purchase_turns_the_signed_in_accounts_status_to_pro_and_an_expiration_turns_it_back()
    {
        await using var server = await StartAsync(hosted: true);
        var userId = await server.JoinAsync(Email, Password);
        var expires = DateTimeOffset.UtcNow.AddDays(7);

        var before = await server.StatusAsync();
        Assert.False(before.GetProperty("pro").GetBoolean());
        Assert.Equal("none", before.GetProperty("status").GetString());

        (await server.PostEventAsync(Secret, Body("INITIAL_PURCHASE", userId, expires))).EnsureSuccessStatusCode();

        var during = await server.StatusAsync();
        Assert.True(during.GetProperty("pro").GetBoolean());
        Assert.Equal("active", during.GetProperty("status").GetString());
        Assert.Equal(expires.ToUnixTimeMilliseconds(), during.GetProperty("expiresAt").GetDateTimeOffset().ToUnixTimeMilliseconds());
        Assert.True(during.GetProperty("features").GetProperty("csvExport").GetBoolean());
        Assert.True(during.GetProperty("features").GetProperty("fullHistory").GetBoolean());
        Assert.True(during.GetProperty("features").GetProperty("noWatermark").GetBoolean());
        Assert.Equal(100, during.GetProperty("limits").GetProperty("checksPerDay").GetInt32());

        (await server.PostEventAsync(Secret, Body("EXPIRATION", userId, DateTimeOffset.UtcNow.AddSeconds(-1),
                                                  at: DateTimeOffset.UtcNow.AddSeconds(1)))).EnsureSuccessStatusCode();

        var after = await server.StatusAsync();
        Assert.False(after.GetProperty("pro").GetBoolean());
        Assert.Equal("expired", after.GetProperty("status").GetString());
        Assert.False(after.GetProperty("features").GetProperty("csvExport").GetBoolean());
        Assert.Equal(3, after.GetProperty("limits").GetProperty("checksPerDay").GetInt32());
    }

    [Fact]
    public async Task One_accounts_purchase_does_not_show_on_another_accounts_status()
    {
        await using var server = await StartAsync(hosted: true);
        var buyer = await server.JoinAsync(Email, Password);
        (await server.PostEventAsync(Secret, Body("INITIAL_PURCHASE", buyer, DateTimeOffset.UtcNow.AddDays(7)))).EnsureSuccessStatusCode();

        // Signing in as somebody else on the same client replaces the session.
        await server.JoinAsync("other@example.com", Password);
        var status = await server.StatusAsync();

        Assert.False(status.GetProperty("pro").GetBoolean());
    }

    [Fact]
    public async Task The_status_takes_no_account_id_from_the_caller()
    {
        await using var server = await StartAsync(hosted: true);
        var buyer = await server.JoinAsync(Email, Password);
        (await server.PostEventAsync(Secret, Body("INITIAL_PURCHASE", buyer, DateTimeOffset.UtcNow.AddDays(7)))).EnsureSuccessStatusCode();
        await server.JoinAsync("other@example.com", Password);

        var response = await server.Client.GetAsync($"{RevenueCat.StatusPath}?userId={buyer}&app_user_id={buyer}");
        var status = await response.Content.ReadFromJsonAsync<JsonElement>();

        Assert.False(status.GetProperty("pro").GetBoolean());
    }

    // ── The desktop build ────────────────────────────────────────────────────────────────────

    [Fact]
    public async Task Desktop_maps_neither_endpoint_and_registers_nothing()
    {
        await using var server = await StartAsync(hosted: false);

        var webhook = await server.PostEventAsync(Secret, Body("INITIAL_PURCHASE", 1, Start.AddDays(7)));
        var status  = await server.Client.GetAsync(RevenueCat.StatusPath);

        Assert.Equal(HttpStatusCode.NotFound, webhook.StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, status.StatusCode);
        Assert.Null(server.Subscriptions);
        Assert.Null(server.Services.GetService<SubscriptionEntitlements>());
        Assert.Null(server.Services.GetService<RevenueCatClient>());
    }

    // ── Plumbing ─────────────────────────────────────────────────────────────────────────────

    private static string Body(string type, long userId, DateTimeOffset expires, DateTimeOffset? at = null) =>
        RevenueCatWebhookTests.Event(type, expires, at ?? DateTimeOffset.UtcNow,
                                     appUserId: userId.ToString(System.Globalization.CultureInfo.InvariantCulture));

    private static StringContent Json(string body) => new(body, Encoding.UTF8, "application/json");

    private static async Task<TestServer> StartAsync(bool hosted, string? secret = Secret)
    {
        var root = Path.Combine(Path.GetTempPath(), "ing-revenuecat-endpoint-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        var db = Path.Combine(root, "users.db");

        var builder = WebApplication.CreateBuilder(new WebApplicationOptions
        {
            ContentRootPath = root,
            EnvironmentName = "Production",
        });
        builder.Logging.ClearProviders();
        builder.WebHost.UseUrls("http://127.0.0.1:0");

        // No REVENUECAT_SECRET_KEY: the REST backstop is off, so nothing here can reach the network.
        builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
        {
            [RevenueCat.WebhookAuthSetting] = secret,
            [RevenueCat.SecretKeySetting]   = "",
        });

        // Scratch tables, registered first so the TryAddSingletons leave them alone.
        builder.Services.AddSingleton(new UserStore(db));
        builder.Services.AddSingleton(new SignInThrottle(db));
        builder.Services.AddSingleton(new SessionStore(db));
        if (hosted) builder.Services.AddSingleton(new SubscriptionStore(db));

        HostedAuth.AddAccounts(builder, hosted, secureCookie: false);
        RevenueCat.AddSubscriptions(builder, hosted);

        var app = builder.Build();
        HostedAuth.UseSignedInUser(app, hosted);
        HostedAuth.RequireSignIn(app, hosted);
        HostedAuth.MapAccountEndpoints(app, hosted);
        RevenueCat.MapSubscriptions(app, hosted);

        await app.StartAsync();
        return new TestServer(app, root);
    }

    private sealed class TestServer : IAsyncDisposable
    {
        private readonly WebApplication _app;
        private readonly string _root;

        /// <summary>A browser: cookie jar, CSRF token echoed on every POST.</summary>
        public HttpClient Client { get; }
        public Uri BaseAddress => Client.BaseAddress!;
        public IServiceProvider Services => _app.Services;
        public SubscriptionStore? Subscriptions { get; }

        public TestServer(WebApplication app, string root)
        {
            _app  = app;
            _root = root;
            Subscriptions = app.Services.GetService<SubscriptionStore>();

            var jar = new CookieContainer();
            Client = new HttpClient(new CsrfClientHandler(jar, new HttpClientHandler
            {
                UseCookies        = true,
                CookieContainer   = jar,
                AllowAutoRedirect = false,
            }))
            {
                BaseAddress = new Uri(app.Urls.First()),
            };
        }

        /// <summary>Sign up, sign in, and return the new account's id.</summary>
        public async Task<long> JoinAsync(string email, string password)
        {
            (await Client.PostAsJsonAsync(HostedAuth.SignUpApi, new { email, password, name = "Dana Ellis" })).EnsureSuccessStatusCode();
            (await Client.PostAsJsonAsync(HostedAuth.SignInApi, new { email, password })).EnsureSuccessStatusCode();
            return _app.Services.GetRequiredService<UserStore>().FindByEmail(email)!.Id;
        }

        /// <summary>RevenueCat's server: no cookies, no CSRF token, only the Authorization header.</summary>
        public async Task<HttpResponseMessage> PostEventAsync(string? authorization, string body)
        {
            using var bare = new HttpClient { BaseAddress = BaseAddress };
            using var request = new HttpRequestMessage(HttpMethod.Post, RevenueCat.WebhookPath) { Content = Json(body) };
            if (authorization is not null) request.Headers.TryAddWithoutValidation("Authorization", authorization);
            return await bare.SendAsync(request);
        }

        public async Task<JsonElement> StatusAsync()
        {
            var response = await Client.GetAsync(RevenueCat.StatusPath);
            response.EnsureSuccessStatusCode();
            return await response.Content.ReadFromJsonAsync<JsonElement>();
        }

        public async ValueTask DisposeAsync()
        {
            Client.Dispose();
            await _app.StopAsync();
            await _app.DisposeAsync();
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            try { Directory.Delete(_root, recursive: true); } catch { /* scratch */ }
        }
    }
}
