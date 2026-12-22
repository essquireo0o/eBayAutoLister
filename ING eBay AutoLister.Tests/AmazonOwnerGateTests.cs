using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using ING_eBay_AutoLister.Models;
using ING_eBay_AutoLister.Services;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace ING_eBay_AutoLister.Tests;

/// <summary>
/// The hosted wiring end to end: real sign-in, two real accounts, the real Amazon routes, and an
/// Amazon that is a stub. What is proven is that the owner's seller account answers the owner and
/// nobody else — and that nothing a non-owner sends reaches Amazon.
/// </summary>
public class AmazonOwnerGateTests
{
    private const string Password = "correct horse battery staple 42";
    private const string OwnerEmail = "owner@example.com";
    private const string OtherEmail = "stranger@example.com";

    private const string Accepted = """{"sku":"ING-TEST-001","status":"ACCEPTED","submissionId":"7b1e4f92","issues":[]}""";

    private static AmazonOfferRequest Offer() => new()
    {
        Asin = "B08N5WRWNW", Sku = "ING-TEST-001", Condition = "new_new", Price = 549.99m, Quantity = 3,
    };

    // ── Somebody who is not the owner ────────────────────────────────────────────────────────

    [Fact]
    public async Task A_non_owner_cannot_submit_an_offer_and_nothing_reaches_Amazon()
    {
        await using var server = await GateServer.StartAsync(owner: true, consented: true);
        using var stranger = await server.SignInAsync(OtherEmail);

        var response = await stranger.PostAsJsonAsync(AmazonSubmitEndpoints.OfferPath, Offer());
        var answer = await response.Content.ReadFromJsonAsync<JsonElement>();

        // 200 with a state, like every other Amazon answer — not a bare 403.
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("not_your_amazon_account", answer.GetProperty("state").GetString());
        Assert.False(answer.GetProperty("awaitingAmazon").GetBoolean());
        Assert.Empty(server.Amazon.Requests);
    }

    [Theory]
    [InlineData("POST", "/api/amazon/offer/report")]
    [InlineData("POST", "/api/amazon/product")]
    [InlineData("GET",  "/api/amazon/listing-state?sku=ING-TEST-001")]
    [InlineData("GET",  "/api/amazon/listing-state/report?sku=ING-TEST-001")]
    [InlineData("POST", "/api/amazon/listing-fill")]
    [InlineData("POST", "/api/amazon/listing-fill/report")]
    [InlineData("POST", "/api/amazon/product-form")]
    [InlineData("GET",  "/api/amazon/product-form/types?title=Sony+WH-1000XM4")]
    [InlineData("GET",  "/api/amazon/product-form/types?query=headphones")]
    [InlineData("POST", "/api/amazon/consent")]
    [InlineData("GET",  "/api/amazon/restrictions?asin=B08N5WRWNW&condition=new_new")]
    [InlineData("GET",  "/api/amazon/fees?asin=B08N5WRWNW&price=549.99")]
    [InlineData("GET",  "/amazon")]
    public async Task Every_seller_private_route_refuses_a_non_owner(string method, string path)
    {
        await using var server = await GateServer.StartAsync(owner: true, consented: true);
        using var stranger = await server.SignInAsync(OtherEmail);

        using var request = new HttpRequestMessage(new HttpMethod(method), path);
        if (method == "POST")
            request.Content = JsonContent.Create(path.EndsWith("/consent", StringComparison.Ordinal)
                ? new { agree = false }
                : (object)new { sku = "ING-TEST-001", asin = "B08N5WRWNW", title = "Sony WH-1000XM4", productType = "HEADPHONES" });

        var response = await stranger.SendAsync(request);
        var body = await response.Content.ReadAsStringAsync();

        Assert.Contains("not available on this account", body, StringComparison.Ordinal);
        Assert.Empty(server.Amazon.Requests);

        // The stranger could not withdraw the owner's agreement either.
        Assert.NotEqual("", server.Consent.At);
    }

    [Fact]
    public async Task With_no_owner_configured_even_the_first_account_is_refused()
    {
        await using var server = await GateServer.StartAsync(owner: false, consented: false);
        using var first = await server.SignInAsync(OwnerEmail);

        var answer = await (await first.PostAsJsonAsync(AmazonSubmitEndpoints.OfferPath, Offer()))
            .Content.ReadFromJsonAsync<JsonElement>();

        Assert.Equal("not_your_amazon_account", answer.GetProperty("state").GetString());
        Assert.Equal("owner_not_configured", answer.GetProperty("code").GetString());
        Assert.Empty(server.Amazon.Requests);
    }

    [Fact]
    public async Task A_non_owner_asking_about_access_learns_only_that_it_is_not_theirs()
    {
        await using var server = await GateServer.StartAsync(owner: true, consented: true);
        using var stranger = await server.SignInAsync(OtherEmail);

        var answer = await stranger.GetFromJsonAsync<JsonElement>(AmazonAccessEndpoints.AccessPath);

        Assert.False(answer.GetProperty("canList").GetBoolean());
        Assert.False(answer.GetProperty("configured").GetBoolean());
        Assert.Equal(JsonValueKind.Null, answer.GetProperty("consentAt").ValueKind);
    }

    [Fact]
    public async Task A_non_owner_cannot_tick_the_production_box_through_the_settings_save()
    {
        // The hole behind the hole: the Amazon page saves through /api/setup/save, which writes the
        // caller's own row, and the options used to be built from whichever row asked first.
        await using var server = await GateServer.StartAsync(owner: true, consented: false);
        using var stranger = await server.SignInAsync(OtherEmail);

        var answer = await (await stranger.PostAsJsonAsync("/api/setup/save", new
        {
            AmazonProductionConsent = true, AmazonSandbox = false,
            AmazonClientId = "amzn1.application-oa2-client.theirs", AmazonSellerId = "ASTRANGER",
        })).Content.ReadFromJsonAsync<JsonElement>();

        Assert.Equal("not_your_amazon_account", answer.GetProperty("state").GetString());
        Assert.Equal("", server.Consent.At);

        // And the deployment's options are still the server's own, not the stranger's.
        var options = server.Options;
        Assert.Equal("amzn1.application-oa2-client.stub", options.ClientId);
        Assert.Equal("", options.ProductionConsentAt);
        Assert.Equal("production_refused", AmazonSubmitGuard.Check(options)!.Code);
    }

    [Fact]
    public async Task A_non_owner_can_still_save_their_ordinary_settings()
    {
        await using var server = await GateServer.StartAsync(owner: true, consented: false);
        using var stranger = await server.SignInAsync(OtherEmail);

        var answer = await (await stranger.PostAsJsonAsync("/api/setup/save", new { DefaultPostalCode = "02360" }))
            .Content.ReadFromJsonAsync<JsonElement>();

        Assert.Equal("saved", answer.GetProperty("state").GetString());
    }

    [Fact]
    public async Task The_catalogue_search_stays_open_to_everybody()
    {
        await using var server = await GateServer.StartAsync(owner: true, consented: false,
            """{"items":[{"asin":"B0863TXGM3","summaries":[{"marketplaceId":"ATVPDKIKX0DER","itemName":"Sony WH-1000XM4","brand":"Sony"}]}]}""");
        using var stranger = await server.SignInAsync(OtherEmail);

        var answer = await stranger.GetFromJsonAsync<JsonElement>("/api/amazon/catalog?query=sony+wh-1000xm4");

        Assert.Equal("ok", answer.GetProperty("status").GetString());
        Assert.Equal("B0863TXGM3", answer.GetProperty("matches")[0].GetProperty("asin").GetString());
        Assert.All(server.Amazon.Requests, r => Assert.Equal(HttpMethod.Get, r.Method));
    }

    [Theory]
    [InlineData("/api/amazon/restrictions?asin=B08N5WRWNW&condition=new_new")]
    [InlineData("/api/amazon/fees?asin=B08N5WRWNW&price=549.99")]
    public async Task Restrictions_and_fees_tell_a_non_owner_nothing_and_ask_Amazon_nothing(string path)
    {
        await using var server = await GateServer.StartAsync(owner: true, consented: true, """{"restrictions":[]}""");
        using var stranger = await server.SignInAsync(OtherEmail);

        var answer = await stranger.GetFromJsonAsync<JsonElement>(path);

        Assert.Equal("not_your_amazon_account", answer.GetProperty("state").GetString());
        Assert.Equal("not_owner", answer.GetProperty("code").GetString());
        Assert.False(answer.TryGetProperty("allowed", out _));
        Assert.False(answer.TryGetProperty("takeHome", out _));
        Assert.Empty(server.Amazon.Requests);

        using var anonymous = server.NewClient();
        Assert.Equal(HttpStatusCode.Unauthorized, (await anonymous.GetAsync(path)).StatusCode);
        Assert.Empty(server.Amazon.Requests);
    }

    [Fact]
    public async Task The_owner_is_answered_on_restrictions_and_fees_before_agreeing_to_anything()
    {
        // Both are reads, so the production agreement is not needed for them.
        await using var server = await GateServer.StartAsync(owner: true, consented: false,
            """{"restrictions":[]}""",
            """{"payload":{"FeesEstimateResult":{"Status":"Success","FeesEstimate":{"TimeOfFeesEstimation":"2026-12-22T21:15:02.000Z","TotalFeesEstimate":{"CurrencyCode":"USD","Amount":82.50},"FeeDetailList":[{"FeeType":"ReferralFee","FeeAmount":{"CurrencyCode":"USD","Amount":82.50},"FinalFee":{"CurrencyCode":"USD","Amount":82.50}}]}}}}""");
        using var owner = await server.SignInAsync(OwnerEmail);

        var allowed = await owner.GetFromJsonAsync<JsonElement>("/api/amazon/restrictions?asin=B08N5WRWNW&condition=new_new");
        Assert.Equal("ok", allowed.GetProperty("status").GetString());
        Assert.True(allowed.GetProperty("allowed").GetBoolean());

        var fees = await owner.GetFromJsonAsync<JsonElement>("/api/amazon/fees?asin=B08N5WRWNW&price=549.99");
        Assert.Equal("ok", fees.GetProperty("status").GetString());
        Assert.Equal(82.50m, fees.GetProperty("totalFees").GetDecimal());
        Assert.Equal(467.49m, fees.GetProperty("takeHome").GetDecimal());

        Assert.Equal([HttpMethod.Get, HttpMethod.Post], server.Amazon.Requests.Select(r => r.Method));
        Assert.Contains("/listings/2021-08-01/restrictions", server.Amazon.Requests[0].Url, StringComparison.Ordinal);
        Assert.EndsWith("/products/fees/v0/items/B08N5WRWNW/feesEstimate", server.Amazon.Requests[1].Url, StringComparison.Ordinal);
        Assert.Equal("", server.Consent.At);
    }

    [Fact]
    public async Task Nobody_signed_in_reaches_none_of_it()
    {
        await using var server = await GateServer.StartAsync(owner: true, consented: true);
        using var anonymous = server.NewClient();

        Assert.Equal(HttpStatusCode.Unauthorized, (await anonymous.GetAsync(AmazonAccessEndpoints.AccessPath)).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await anonymous.GetAsync("/api/amazon/catalog?query=sony")).StatusCode);
        Assert.Empty(server.Amazon.Requests);
    }

    // ── The owner ────────────────────────────────────────────────────────────────────────────

    [Fact]
    public async Task The_owner_agrees_and_the_next_submission_goes_without_a_restart()
    {
        await using var server = await GateServer.StartAsync(owner: true, consented: false, Accepted);
        using var owner = await server.SignInAsync(OwnerEmail);

        // Production, no agreement: refused before anything is sent.
        var before = await (await owner.PostAsJsonAsync(AmazonSubmitEndpoints.OfferPath, Offer()))
            .Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal(AmazonSubmissionState.NotConfigured, before.GetProperty("state").GetString());
        Assert.Empty(server.Amazon.Requests);

        var access = await owner.GetFromJsonAsync<JsonElement>(AmazonAccessEndpoints.AccessPath);
        Assert.False(access.GetProperty("canList").GetBoolean());
        Assert.True(access.GetProperty("needsConsent").GetBoolean());

        var agreed = await (await owner.PostAsJsonAsync(AmazonAccessEndpoints.ConsentPath, new { agree = true }))
            .Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal("agreed", agreed.GetProperty("state").GetString());
        Assert.True(agreed.GetProperty("access").GetProperty("canList").GetBoolean());
        Assert.Equal(JsonValueKind.String, agreed.GetProperty("access").GetProperty("consentAt").ValueKind);

        // Same process, same options object, and now it is sent — to the stub.
        var after = await (await owner.PostAsJsonAsync(AmazonSubmitEndpoints.OfferPath, Offer()))
            .Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal(AmazonSubmissionState.Submitted, after.GetProperty("state").GetString());
        Assert.True(after.GetProperty("awaitingAmazon").GetBoolean());
        Assert.Equal(HttpMethod.Put, Assert.Single(server.Amazon.Requests).Method);

        // And withdrawing closes it again.
        var withdrawn = await (await owner.PostAsJsonAsync(AmazonAccessEndpoints.ConsentPath, new { agree = false }))
            .Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal("withdrawn", withdrawn.GetProperty("state").GetString());
        Assert.True(withdrawn.GetProperty("access").GetProperty("needsConsent").GetBoolean());

        var closed = await (await owner.PostAsJsonAsync(AmazonSubmitEndpoints.OfferPath, Offer()))
            .Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal(AmazonSubmissionState.NotConfigured, closed.GetProperty("state").GetString());
        Assert.Single(server.Amazon.Requests);
    }

    [Fact]
    public async Task A_consent_request_that_does_not_say_which_changes_nothing()
    {
        await using var server = await GateServer.StartAsync(owner: true, consented: true);
        using var owner = await server.SignInAsync(OwnerEmail);

        var answer = await (await owner.PostAsJsonAsync(AmazonAccessEndpoints.ConsentPath, new { }))
            .Content.ReadFromJsonAsync<JsonElement>();

        Assert.Equal("bad_request", answer.GetProperty("state").GetString());
        Assert.NotEqual("", server.Consent.At);
    }

    [Fact]
    public async Task The_owners_tick_on_the_Amazon_page_is_recorded_for_the_deployment_and_not_in_their_row()
    {
        await using var server = await GateServer.StartAsync(owner: true, consented: false);
        using var owner = await server.SignInAsync(OwnerEmail);

        var answer = await (await owner.PostAsJsonAsync("/api/setup/save", new
        {
            AmazonProductionConsent = true, AmazonClientId = "amzn1.application-oa2-client.typed",
        })).Content.ReadFromJsonAsync<JsonElement>();

        Assert.Equal("saved", answer.GetProperty("state").GetString());
        Assert.NotEqual("", server.Consent.At);

        // Nothing Amazon went into the owner's own row: on hosted the connection is the server's.
        Assert.Equal("", answer.GetProperty("rowClientId").GetString());
        Assert.Equal("", answer.GetProperty("rowConsentAt").GetString());

        var page = await owner.GetStringAsync("/amazon");
        Assert.Contains("Connect Amazon", page, StringComparison.Ordinal);
        Assert.Contains("Agreed ", page, StringComparison.Ordinal);
    }

    // ── The server under test ────────────────────────────────────────────────────────────────

    private sealed record Sent(HttpMethod Method, string Url);

    private sealed class StubAmazon(IEnumerable<string> answers) : HttpMessageHandler
    {
        private readonly Queue<string> _answers = new(answers);

        public List<Sent> Requests { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var url = request.RequestUri!.AbsoluteUri;
            if (url.StartsWith(AmazonEndpoints.LwaTokenUrl, StringComparison.Ordinal))
                return Task.FromResult(Json("""{"access_token":"Atza|StubAccessToken","token_type":"bearer","expires_in":3600}"""));

            Requests.Add(new Sent(request.Method, url));
            return Task.FromResult(Json(_answers.Count > 0 ? _answers.Dequeue() : "{}"));
        }

        private static HttpResponseMessage Json(string body) =>
            new(HttpStatusCode.OK) { Content = new StringContent(body, Encoding.UTF8, "application/json") };
    }

    private sealed class StubFactory(StubAmazon handler) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(handler, disposeHandler: false);
    }

    private sealed class GateServer(WebApplication app, string root, StubAmazon amazon) : IAsyncDisposable
    {
        private readonly List<HttpClient> _clients = [];

        public StubAmazon Amazon => amazon;
        public IAmazonConsent Consent => app.Services.GetRequiredService<IAmazonConsent>();
        public AmazonOptions Options => app.Services.GetRequiredService<AmazonOptions>();

        /// <param name="owner">Whether Credentials:AmazonOwnerUserId names the first account.</param>
        /// <param name="consented">Whether that owner has already agreed to production.</param>
        public static async Task<GateServer> StartAsync(bool owner, bool consented, params string[] answers)
        {
            var root = Path.Combine(Path.GetTempPath(), "ing-amazon-gate", Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(root);

            var settings = new Dictionary<string, string?>
            {
                [CredentialCipher.KeySetting]         = "a-test-only-encryption-key-of-sufficient-length",
                ["Credentials:AmazonClientId"]        = "amzn1.application-oa2-client.stub",
                ["Credentials:AmazonClientSecret"]    = "amzn1.oa2-cs.v1.NotARealSecret",
                ["Credentials:AmazonRefreshToken"]    = "Atzr|NotARealRefreshToken",
                ["Credentials:AmazonMarketplaceId"]   = "ATVPDKIKX0DER",
                ["Credentials:AmazonSellerId"]        = "A1SELLERTOKEN",
                ["Credentials:AmazonSandbox"]         = "false",
            };
            // The first account created is row 1. Asserted below rather than assumed.
            if (owner) settings[AmazonAccessOptions.OwnerSetting] = "1";

            var builder = WebApplication.CreateBuilder(new WebApplicationOptions
            {
                ContentRootPath = root,
                EnvironmentName = "Production",
            });
            builder.Logging.ClearProviders();
            builder.WebHost.UseUrls("http://127.0.0.1:0");
            builder.Configuration.AddInMemoryCollection(settings);

            PerUserData.AddUserScope(builder, hosted: true);
            HostedAuth.AddAccounts(builder, hosted: true, secureCookie: false);
            builder.Services.AddSingleton<ListingDatabase>();
            builder.Services.AddSingleton<ActionLog>();
            PerUserCredentials.AddCredentials(builder, "unused.json", hosted: true);

            var amazon = new StubAmazon(answers);
            builder.Services.AddSingleton<IHttpClientFactory>(new StubFactory(amazon));
            AmazonAccess.AddAmazon(builder, hosted: true);
            builder.Services.AddSingleton<AmazonService>();
            builder.Services.AddSingleton<AmazonCatalogService>();
            builder.Services.AddSingleton<AmazonSellabilityService>();
            builder.Services.AddSingleton(new AmazonSchemaCache(Path.Combine(root, "schemas")));
            builder.Services.AddSingleton<AmazonProductTypeService>();
            builder.Services.AddSingleton<AmazonListingSubmitService>();

            var app = builder.Build();
            HostedAuth.UseSignedInUser(app, hosted: true);
            HostedAuth.RequireSignIn(app, hosted: true);
            HostedAuth.MapAccountEndpoints(app, hosted: true);

            AmazonConnectPage.Map(app);
            AmazonSubmitEndpoints.Map(app);
            AmazonListingFillEndpoints.Map(app);
            AmazonProductForm.Map(app);
            AmazonAccessEndpoints.Map(app);
            AmazonCatalogEndpoints.Map(app);
            AmazonSellabilityEndpoints.Map(app);

            // Shaped like the real /api/setup/save: the same first line, then the same store.
            app.MapPost("/api/setup/save", (CredentialsPatch body, CredentialsStore store, HttpContext http) =>
            {
                if (AmazonAccess.OnSetupSave(body, http) is { } notYourAmazonAccount) return notYourAmazonAccount;

                store.Save(body);
                var row = store.Get();
                return Results.Ok(new { state = "saved", rowClientId = row.AmazonClientId, rowConsentAt = row.AmazonProductionConsentAt });
            });

            await app.StartAsync();

            var server = new GateServer(app, root, amazon);

            var users = app.Services.GetRequiredService<UserStore>();
            Assert.True(users.Create(OwnerEmail, Password, "Owner").Succeeded);
            Assert.True(users.Create(OtherEmail, Password, "Stranger").Succeeded);
            Assert.Equal(1, users.FindByEmail(OwnerEmail)!.Id);
            Assert.NotEqual(1, users.FindByEmail(OtherEmail)!.Id);

            if (consented) server.Consent.Record(agree: true, userId: 1);
            return server;
        }

        public async Task<HttpClient> SignInAsync(string email)
        {
            var client = NewClient();
            var response = await client.PostAsJsonAsync(HostedAuth.SignInApi, new { email, password = Password });
            response.EnsureSuccessStatusCode();
            return client;
        }

        public HttpClient NewClient()
        {
            var jar = new CookieContainer();
            var client = new HttpClient(new CsrfClientHandler(jar, new HttpClientHandler
            {
                UseCookies = true, CookieContainer = jar, AllowAutoRedirect = false,
            }))
            {
                BaseAddress = new Uri(app.Urls.First()),
            };
            _clients.Add(client);
            return client;
        }

        public async ValueTask DisposeAsync()
        {
            foreach (var client in _clients) client.Dispose();
            await app.StopAsync();
            await app.DisposeAsync();
            SqliteConnection.ClearAllPools();
            try { Directory.Delete(root, recursive: true); } catch { /* a temp folder, not the point */ }
        }
    }
}
