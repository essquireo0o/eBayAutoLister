using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Web;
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
/// A subscriber's own Amazon seller account, end to end against fakes: real sign-in, four real
/// accounts, the real routes, and a Login with Amazon and a Selling Partner API that are stubs.
/// </summary>
/// <remarks>
/// The stub's access token names the refresh token it was issued for, and every request the stub
/// receives is kept with the token it carried. So "which seller's grant did this request run on" is
/// read off the request itself — which is what lets these tests prove that user A never acts with
/// user B's grant, and that nobody but the owner acts with the server's.
/// </remarks>
public class AmazonSellerConnectTests
{
    private const string Password   = "correct horse battery staple 42";
    private const string OwnerEmail = "owner@example.com";
    private const string AliceEmail = "alice@example.com";
    private const string BobEmail   = "bob@example.com";
    private const string CarolEmail = "carol@example.com";

    private const string ServerSeller = "A1SELLERTOKEN";
    private const string ServerGrant  = "Atzr|ServerOwnersGrant";
    private const string AliceSeller  = "A2ALICESELLER";
    private const string BobSeller    = "A3BOBSELLER00";

    private const string RedirectUri = "https://app.example.test/api/amazon/connect/return";
    private const string Callback    = "https://sellercentral.amazon.com/apps/authorize/confirm/amzn1.sp.solution.stub";

    private static AmazonOfferRequest Offer(string sku) => new()
    {
        Asin = "B08N5WRWNW", Sku = sku, Condition = "new_new", Price = 549.99m, Quantity = 3,
    };

    // ── The state ────────────────────────────────────────────────────────────────────────────

    private static readonly byte[] Key = Encoding.UTF8.GetBytes("a-signing-key-for-tests-only-0001");

    [Fact]
    public void A_state_names_the_user_it_was_issued_for_and_nobody_else()
    {
        var states = new AmazonConnectState(Key);

        Assert.Equal(AmazonStateCheck.Valid, states.Verify(states.Issue(42), out var user));
        Assert.Equal(42, user);
    }

    [Fact]
    public void A_state_rewritten_to_name_another_user_does_not_verify()
    {
        var states = new AmazonConnectState(Key);
        var state  = states.Issue(42);
        var parts  = state.Split('.');

        // The payload is readable on purpose (it holds a row id and a date); what stops it being
        // edited is the signature. Swap the user id and keep the signature: refused.
        var payload = Encoding.UTF8.GetString(Convert.FromBase64String(Pad(parts[0])));
        Assert.StartsWith("1.42.", payload);
        var forged = Convert.ToBase64String(Encoding.UTF8.GetBytes(payload.Replace("1.42.", "1.43.")))
            .TrimEnd('=').Replace('+', '-').Replace('/', '_');

        Assert.Equal(AmazonStateCheck.BadSignature, states.Verify(forged + "." + parts[1], out var user));
        Assert.Equal(0, user);
    }

    [Fact]
    public void A_state_signed_with_another_key_does_not_verify()
    {
        var theirs = new AmazonConnectState(Encoding.UTF8.GetBytes("somebody-elses-signing-key-000002"));

        Assert.Equal(AmazonStateCheck.BadSignature, new AmazonConnectState(Key).Verify(theirs.Issue(42), out _));
    }

    [Fact]
    public void A_state_expires()
    {
        var now    = new DateTimeOffset(2026, 12, 22, 12, 0, 0, TimeSpan.Zero);
        var states = new AmazonConnectState(Key, () => now);
        var state  = states.Issue(42);

        now += AmazonConnectState.Lifetime - TimeSpan.FromSeconds(1);
        Assert.Equal(AmazonStateCheck.Valid, states.Verify(state, out _));

        now += TimeSpan.FromSeconds(1);
        Assert.Equal(AmazonStateCheck.Expired, states.Verify(state, out var user));
        Assert.Equal(0, user);
        Assert.False(states.Consume(state));
    }

    [Fact]
    public void A_state_is_spent_once()
    {
        var states = new AmazonConnectState(Key);
        var state  = states.Issue(42);

        Assert.True(states.Consume(state));
        Assert.False(states.Consume(state));
        Assert.Equal(AmazonStateCheck.Used, states.Verify(state, out _));
    }

    [Theory]
    [InlineData(null, AmazonStateCheck.Missing)]
    [InlineData("", AmazonStateCheck.Missing)]
    [InlineData("not-a-state", AmazonStateCheck.Malformed)]
    [InlineData("a.b.c", AmazonStateCheck.Malformed)]
    [InlineData("$$$.$$$", AmazonStateCheck.Malformed)]
    public void Anything_that_is_not_a_state_is_refused(string? state, AmazonStateCheck expected) =>
        Assert.Equal(expected, new AmazonConnectState(Key).Verify(state, out _));

    private static string Pad(string text)
    {
        var padded = text.Replace('-', '+').Replace('_', '/');
        return padded + new string('=', (4 - padded.Length % 4) % 4);
    }

    // ── The addresses ────────────────────────────────────────────────────────────────────────

    [Fact]
    public void The_consent_address_is_Seller_Central_with_the_application_and_the_state()
    {
        Assert.Equal(
            "https://sellercentral.amazon.com/apps/authorize/consent?application_id=amzn1.sp.solution.stub&state=abc.def",
            AmazonSellerCentral.ConsentUrl("https://sellercentral.amazon.com", "amzn1.sp.solution.stub", "abc.def", draft: false));

        Assert.EndsWith("&version=beta",
            AmazonSellerCentral.ConsentUrl("https://sellercentral.amazon.com", "amzn1.sp.solution.stub", "abc.def", draft: true));
    }

    [Theory]
    [InlineData("ATVPDKIKX0DER", "https://sellercentral.amazon.com")]
    [InlineData("A2EUQ1WTGCTBG2", "https://sellercentral.amazon.ca")]
    [InlineData("A1AM78C64UM0Y8", "https://sellercentral.amazon.com.mx")]
    [InlineData("A2Q3Y263D00KWC", "https://sellercentral.amazon.com.br")]
    public void Seller_Central_is_looked_up_from_the_marketplace(string marketplace, string expected) =>
        Assert.Equal(expected, AmazonSellerCentral.BaseUrl(marketplace));

    [Fact]
    public void An_unknown_marketplace_has_no_Seller_Central_address_unless_one_is_set()
    {
        Assert.Null(AmazonSellerCentral.BaseUrl("A1F83G8C2ARO7P"));
        Assert.Null(AmazonSellerCentral.BaseUrl(""));
        Assert.Equal("https://sellercentral.amazon.co.uk",
            AmazonSellerCentral.BaseUrl("A1F83G8C2ARO7P", "https://sellercentral.amazon.co.uk/"));
        Assert.Null(AmazonSellerCentral.BaseUrl("ATVPDKIKX0DER", "http://sellercentral.amazon.com"));
    }

    [Theory]
    [InlineData("https://sellercentral.amazon.com/apps/authorize/confirm/x", true)]
    [InlineData("https://amazon.com/apps/authorize/confirm/x", true)]
    [InlineData("https://www.amazon.com/apps/authorize/confirm/x", true)]
    [InlineData("http://sellercentral.amazon.com/apps/authorize/confirm/x", false)]
    [InlineData("https://sellercentral.amazon.com.evil.example/confirm", false)]
    [InlineData("https://evilamazon.com/confirm", false)]
    [InlineData("https://evil.example/?u=sellercentral.amazon.com", false)]
    [InlineData("https://user@sellercentral.amazon.com/confirm", false)]
    [InlineData("/apps/authorize/confirm/x", false)]
    [InlineData("", false)]
    [InlineData(null, false)]
    public void The_log_in_step_only_sends_the_browser_back_to_Amazon(string? callback, bool allowed) =>
        Assert.Equal(allowed, AmazonSellerCentral.IsAmazonCallback(callback, "https://sellercentral.amazon.com"));

    [Fact]
    public void The_feature_is_off_unless_the_setting_is_the_literal_true()
    {
        static AmazonSellerConnectOptions Read(string? value) => AmazonSellerConnectOptions.FromConfiguration(
            new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
            {
                [AmazonSellerConnectOptions.EnabledSetting] = value,
            }).Build());

        Assert.False(Read(null).Enabled);
        Assert.False(Read("").Enabled);
        Assert.False(Read("yes").Enabled);
        Assert.False(Read("1").Enabled);
        Assert.False(Read("false").Enabled);
        Assert.True(Read("true").Enabled);
    }

    // ── The gate, as a rule ──────────────────────────────────────────────────────────────────

    [Fact]
    public void The_gate_is_that_the_grant_you_are_using_is_your_own()
    {
        var hosted = new AmazonAccessOptions(Hosted: true, OwnerUserId: "1");

        // Their own grant: allowed, owner or not, and even where no owner is configured at all.
        Assert.Equal("own_grant", AmazonAccess.Decide(hosted, 7, hasOwnGrant: true, canConnect: true).Code);
        Assert.Equal("own_grant", AmazonAccess.Decide(new AmazonAccessOptions(true, ""), 7, hasOwnGrant: true, canConnect: true).Code);

        // The owner keeps the server-wide grant.
        Assert.Equal("owner", AmazonAccess.Decide(hosted, 1, hasOwnGrant: false, canConnect: true).Code);

        // Everybody else is asked to connect, and is not allowed.
        var other = AmazonAccess.Decide(hosted, 7, hasOwnGrant: false, canConnect: true);
        Assert.False(other.Allowed);
        Assert.Equal(AmazonAccess.NotConnectedCode, other.Code);

        // With the feature off nothing has changed.
        Assert.Equal("not_owner", AmazonAccess.Decide(hosted, 7).Code);
        Assert.Equal("not_signed_in", AmazonAccess.Decide(hosted, null, hasOwnGrant: true, canConnect: true).Code);
    }

    [Fact]
    public void The_servers_grant_lent_to_somebody_else_cannot_submit_whatever_the_owner_agreed_to()
    {
        var server = new AmazonOptions
        {
            ClientId = "id", ClientSecret = "secret", RefreshToken = ServerGrant, MarketplaceId = "ATVPDKIKX0DER",
            SellerId = ServerSeller, Sandbox = false, ProductionConsentAt = "2026-12-22 10:00:00Z",
        };
        Assert.Null(AmazonSubmitGuard.Check(server));

        var lent = server.AsSharedReadOnly();
        Assert.True(lent.ReadOnlyShare);
        Assert.Equal("", lent.ProductionConsentAt);
        Assert.Equal("not_your_grant", AmazonSubmitGuard.Check(lent)!.Code);

        // And a seller's own options carry nothing of the server's grant or agreement.
        var own = server.ForSeller(7, "Atzr|Theirs", "ATHEIRS", () => "");
        Assert.Equal("Atzr|Theirs", own.RefreshToken);
        Assert.Equal("ATHEIRS", own.SellerId);
        Assert.Equal("", own.ProductionConsentAt);
        Assert.Equal("production_refused", AmazonSubmitGuard.Check(own)!.Code);
    }

    // ── Switched off ─────────────────────────────────────────────────────────────────────────

    [Fact]
    public async Task With_the_setting_off_nothing_can_be_started_finished_or_stored()
    {
        await using var server = await ConnectServer.StartAsync(enabled: false);
        using var alice = await server.SignInAsync(AliceEmail);

        var start = await Json(await alice.PostAsJsonAsync(AmazonSellerConnectEndpoints.StartPath, new { }));
        Assert.Equal("not_available", start.GetProperty("status").GetString());
        Assert.Equal("", start.GetProperty("url").GetString());
        Assert.Equal("", start.GetProperty("consentUrl").GetString());

        var status = await Json(await alice.GetAsync(AmazonSellerConnectEndpoints.StatusPath));
        Assert.False(status.GetProperty("available").GetBoolean());
        Assert.Equal("not_available", status.GetProperty("state").GetString());

        // A state this very server would sign is still no use: the browser routes are closed.
        var state = server.States.Issue(server.IdOf(AliceEmail));
        using var browser = server.NewClient();
        Assert.Equal(HttpStatusCode.NotFound, (await browser.GetAsync($"{AmazonSellerConnectEndpoints.GoPath}?state={state}")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await browser.GetAsync(
            $"{AmazonSellerConnectEndpoints.LoginPath}?amazon_callback_uri={Uri.EscapeDataString(Callback)}&amazon_state=x")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await browser.GetAsync(
            $"{AmazonSellerConnectEndpoints.ReturnPath}?state={state}&selling_partner_id={AliceSeller}&spapi_oauth_code=code-alice")).StatusCode);

        Assert.Empty(server.Amazon.Exchanges);
        Assert.False(server.TableExists("amazon_seller_grants"));

        // And the owner gate is exactly what it was.
        var access = await Json(await alice.GetAsync(AmazonAccessEndpoints.AccessPath));
        Assert.Equal("not_your_amazon_account", access.GetProperty("state").GetString());
        Assert.False(access.GetProperty("canConnect").GetBoolean());

        var refused = await Json(await alice.PostAsJsonAsync(AmazonSubmitEndpoints.OfferPath, Offer("ALICE-1")));
        Assert.Equal("not_your_amazon_account", refused.GetProperty("state").GetString());
        Assert.Equal("not_owner", refused.GetProperty("code").GetString());
        Assert.Empty(server.Amazon.Requests);
    }

    [Fact]
    public async Task With_the_setting_off_a_grant_already_in_the_table_is_not_used()
    {
        await using var server = await ConnectServer.StartAsync(enabled: false);
        server.NewStore().Save(server.IdOf(AliceEmail), new AmazonSellerGrant("Atzr|Left-Over", AliceSeller, "2026-12-01T00:00:00Z"));
        using var alice = await server.SignInAsync(AliceEmail);

        var refused = await Json(await alice.GetAsync($"{AmazonSellabilityEndpoints.RestrictionsPath}?asin=B08N5WRWNW"));

        Assert.Equal("not_your_amazon_account", refused.GetProperty("state").GetString());
        Assert.Empty(server.Amazon.Requests);
    }

    // ── Starting ─────────────────────────────────────────────────────────────────────────────

    [Fact]
    public async Task Starting_needs_a_signed_in_user()
    {
        await using var server = await ConnectServer.StartAsync();
        using var nobody = server.NewClient();

        var response = await nobody.PostAsJsonAsync(AmazonSellerConnectEndpoints.StartPath, new { });

        Assert.Contains(response.StatusCode, new[] { HttpStatusCode.Unauthorized, HttpStatusCode.Forbidden });
        Assert.Contains((await nobody.GetAsync(AmazonSellerConnectEndpoints.StatusPath)).StatusCode,
            new[] { HttpStatusCode.Unauthorized, HttpStatusCode.Forbidden });
    }

    [Fact]
    public async Task Starting_returns_the_Seller_Central_consent_address_with_a_state_bound_to_the_caller()
    {
        await using var server = await ConnectServer.StartAsync();
        using var alice = await server.SignInAsync(AliceEmail);

        var start = await Json(await alice.PostAsJsonAsync(AmazonSellerConnectEndpoints.StartPath, new { }));

        Assert.Equal("ok", start.GetProperty("status").GetString());

        var consent = new Uri(start.GetProperty("consentUrl").GetString()!);
        Assert.Equal("https://sellercentral.amazon.com/apps/authorize/consent", consent.GetLeftPart(UriPartial.Path));
        var query = HttpUtility.ParseQueryString(consent.Query);
        Assert.Equal("amzn1.sp.solution.stub", query["application_id"]);
        Assert.Null(query["version"]);

        Assert.Equal(AmazonStateCheck.Valid, server.States.Verify(query["state"], out var user));
        Assert.Equal(server.IdOf(AliceEmail), user);

        // What the app opens is this site's own hop, carrying the same state.
        var open = new Uri(start.GetProperty("url").GetString()!);
        Assert.Equal(AmazonSellerConnectEndpoints.GoPath, open.AbsolutePath);
        Assert.Equal(query["state"], HttpUtility.ParseQueryString(open.Query)["state"]);

        // Neither address carries anything of the application's secret or anybody's grant.
        var text = start.GetRawText();
        Assert.DoesNotContain("NotARealSecret", text);
        Assert.DoesNotContain("Atzr|", text);
        Assert.Empty(server.Amazon.Exchanges);
    }

    [Fact]
    public async Task A_deployment_that_is_switched_on_but_has_no_application_id_starts_nothing()
    {
        await using var server = await ConnectServer.StartAsync(applicationId: "");
        using var alice = await server.SignInAsync(AliceEmail);

        var start = await Json(await alice.PostAsJsonAsync(AmazonSellerConnectEndpoints.StartPath, new { }));

        Assert.Equal("not_configured", start.GetProperty("status").GetString());
        Assert.Equal("", start.GetProperty("consentUrl").GetString());
    }

    // ── The whole round trip ─────────────────────────────────────────────────────────────────

    [Fact]
    public async Task The_round_trip_stores_the_grant_encrypted_in_the_row_of_the_user_who_started()
    {
        await using var server = await ConnectServer.StartAsync();
        using var alice = await server.SignInAsync(AliceEmail);

        var start = await Json(await alice.PostAsJsonAsync(AmazonSellerConnectEndpoints.StartPath, new { }));
        var open  = new Uri(start.GetProperty("url").GetString()!);
        var state = HttpUtility.ParseQueryString(open.Query)["state"]!;

        // The system browser: no session with this site at all.
        using var browser = server.NewClient();

        var go = await browser.GetAsync(open.PathAndQuery);
        Assert.Equal(HttpStatusCode.Redirect, go.StatusCode);
        Assert.Equal(start.GetProperty("consentUrl").GetString(), go.Headers.Location!.OriginalString);
        Assert.Equal("no-referrer", go.Headers.GetValues("Referrer-Policy").Single());

        // Amazon, after consent, loads the log-in address; the browser is sent back to Amazon.
        var login = await browser.GetAsync(
            $"{AmazonSellerConnectEndpoints.LoginPath}?amazon_callback_uri={Uri.EscapeDataString(Callback)}" +
            $"&amazon_state=amzn-state-1&selling_partner_id={AliceSeller}");
        Assert.Equal(HttpStatusCode.Redirect, login.StatusCode);
        var back = login.Headers.Location!;
        Assert.Equal(Callback, back.GetLeftPart(UriPartial.Path));
        var sent = HttpUtility.ParseQueryString(back.Query);
        Assert.Equal("amzn-state-1", sent["amazon_state"]);
        Assert.Equal(state, sent["state"]);
        Assert.Equal(RedirectUri, sent["redirect_uri"]);

        // Amazon then loads the redirect address with the code.
        var finish = await browser.GetAsync(
            $"{AmazonSellerConnectEndpoints.ReturnPath}?state={Uri.EscapeDataString(state)}" +
            $"&selling_partner_id={AliceSeller}&spapi_oauth_code=code-alice");
        var page = await finish.Content.ReadAsStringAsync();
        Assert.Equal(HttpStatusCode.OK, finish.StatusCode);
        Assert.Contains("Amazon seller account connected", page);
        Assert.DoesNotContain("Atzr|", page);
        Assert.DoesNotContain("code-alice", page);

        // One exchange, exactly as Amazon documents it.
        var exchange = Assert.Single(server.Amazon.Exchanges);
        Assert.Equal("authorization_code", exchange["grant_type"]);
        Assert.Equal("code-alice", exchange["code"]);
        Assert.Equal(RedirectUri, exchange["redirect_uri"]);
        Assert.Equal("amzn1.application-oa2-client.stub", exchange["client_id"]);

        // Stored for Alice, and for nobody else.
        var store = server.NewStore();
        var grant = store.Load(server.IdOf(AliceEmail)).Grant!;
        Assert.Equal("Atzr|grant-for-code-alice", grant.RefreshToken);
        Assert.Equal(AliceSeller, grant.SellerId);
        Assert.Equal("", grant.ConsentAt);
        Assert.Null(store.Load(server.IdOf(BobEmail)).Grant);
        Assert.Null(store.Load(server.IdOf(OwnerEmail)).Grant);

        // Encrypted at rest: neither the token nor the seller id is in the database file's row.
        var stored = store.ReadStoredText(server.IdOf(AliceEmail))!;
        Assert.DoesNotContain("Atzr|", stored);
        Assert.DoesNotContain("grant-for-code-alice", stored);
        Assert.DoesNotContain(AliceSeller, stored);
        Assert.DoesNotContain("Atzr|grant-for-code-alice", server.DatabaseText());

        // Never in the log, for anybody.
        var log = string.Join("\n", (await alice.GetStringAsync("/test/log")).Split('\n'));
        Assert.DoesNotContain("Atzr|", log);
        Assert.DoesNotContain("code-alice", log);
        Assert.DoesNotContain(state, log);

        // What each of them is told.
        var mine = await Json(await alice.GetAsync(AmazonSellerConnectEndpoints.StatusPath));
        Assert.Equal("connected", mine.GetProperty("state").GetString());
        Assert.Equal("own", mine.GetProperty("grant").GetString());
        Assert.Equal(AliceSeller, mine.GetProperty("sellerId").GetString());
        Assert.DoesNotContain("Atzr|", mine.GetRawText());

        using var bob = await server.SignInAsync(BobEmail);
        var his = await Json(await bob.GetAsync(AmazonSellerConnectEndpoints.StatusPath));
        Assert.Equal("not_connected", his.GetProperty("state").GetString());
        Assert.Equal("", his.GetProperty("sellerId").GetString());
        Assert.DoesNotContain(AliceSeller, his.GetRawText());

        using var owner = await server.SignInAsync(OwnerEmail);
        var theirs = await Json(await owner.GetAsync(AmazonSellerConnectEndpoints.StatusPath));
        Assert.Equal("server_account", theirs.GetProperty("state").GetString());
        Assert.Equal("server", theirs.GetProperty("grant").GetString());
    }

    // ── Every way of finishing that must store nothing ───────────────────────────────────────

    [Fact]
    public async Task A_return_in_a_browser_that_did_not_start_the_sign_in_stores_nothing()
    {
        await using var server = await ConnectServer.StartAsync();
        var state = server.States.Issue(server.IdOf(AliceEmail));

        // No cookie: the link was opened somewhere other than where the sign-in set out from.
        using var elsewhere = server.NewClient();
        var response = await elsewhere.GetAsync(
            $"{AmazonSellerConnectEndpoints.ReturnPath}?state={Uri.EscapeDataString(state)}&selling_partner_id={AliceSeller}&spapi_oauth_code=code-alice");

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Empty(server.Amazon.Exchanges);
        Assert.Null(server.NewStore().Load(server.IdOf(AliceEmail)).Grant);
    }

    [Fact]
    public async Task A_return_carrying_one_users_state_in_a_browser_holding_anothers_stores_nothing_for_either()
    {
        await using var server = await ConnectServer.StartAsync();
        var alices = server.States.Issue(server.IdOf(AliceEmail));
        var bobs   = server.States.Issue(server.IdOf(BobEmail));

        // Bob's browser set out with Bob's state. It comes back with Alice's.
        using var browser = server.NewClient();
        Assert.Equal(HttpStatusCode.Redirect, (await browser.GetAsync($"{AmazonSellerConnectEndpoints.GoPath}?state={Uri.EscapeDataString(bobs)}")).StatusCode);

        var response = await browser.GetAsync(
            $"{AmazonSellerConnectEndpoints.ReturnPath}?state={Uri.EscapeDataString(alices)}&selling_partner_id={BobSeller}&spapi_oauth_code=code-bob");

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Empty(server.Amazon.Exchanges);
        Assert.Null(server.NewStore().Load(server.IdOf(AliceEmail)).Grant);
        Assert.Null(server.NewStore().Load(server.IdOf(BobEmail)).Grant);
    }

    [Theory]
    [InlineData("forged")]
    [InlineData("missing")]
    [InlineData("no_code")]
    [InlineData("bad_seller")]
    public async Task A_return_that_is_not_a_whole_authorisation_stores_nothing(string what)
    {
        await using var server = await ConnectServer.StartAsync();
        var state = server.States.Issue(server.IdOf(AliceEmail));

        using var browser = server.NewClient();
        await browser.GetAsync($"{AmazonSellerConnectEndpoints.GoPath}?state={Uri.EscapeDataString(state)}");

        var query = what switch
        {
            "forged"     => $"state={Uri.EscapeDataString(state[..^2] + "zz")}&selling_partner_id={AliceSeller}&spapi_oauth_code=code-alice",
            "missing"    => $"selling_partner_id={AliceSeller}&spapi_oauth_code=code-alice",
            "no_code"    => $"state={Uri.EscapeDataString(state)}&selling_partner_id={AliceSeller}",
            _            => $"state={Uri.EscapeDataString(state)}&selling_partner_id={Uri.EscapeDataString("A2;DROP TABLE")}&spapi_oauth_code=code-alice",
        };
        var response = await browser.GetAsync($"{AmazonSellerConnectEndpoints.ReturnPath}?{query}");

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Empty(server.Amazon.Exchanges);
        Assert.Null(server.NewStore().Load(server.IdOf(AliceEmail)).Grant);
    }

    [Fact]
    public async Task The_address_Amazon_returned_cannot_be_used_a_second_time()
    {
        await using var server = await ConnectServer.StartAsync();
        using var browser = server.NewClient();
        var link = await server.ConnectAsync(browser, AliceEmail, AliceSeller, "code-alice");

        // Loaded again, in the same browser, with the same cookie put back by hand.
        var state = HttpUtility.ParseQueryString(link.Split('?')[1])["state"]!;
        using var replay = new HttpRequestMessage(HttpMethod.Get, link.Replace("code-alice", "code-second"));
        replay.Headers.Add("Cookie", $"{AmazonSellerConnectEndpoints.CookieName}={state}");
        var again = await browser.SendAsync(replay);

        Assert.Equal(HttpStatusCode.BadRequest, again.StatusCode);
        Assert.Single(server.Amazon.Exchanges);
        Assert.Equal("Atzr|grant-for-code-alice", server.NewStore().Load(server.IdOf(AliceEmail)).Grant!.RefreshToken);
    }

    [Fact]
    public async Task A_code_Amazon_refuses_stores_nothing_and_the_page_shows_only_Amazons_error_word()
    {
        await using var server = await ConnectServer.StartAsync();
        var state = server.States.Issue(server.IdOf(AliceEmail));
        using var browser = server.NewClient();
        await browser.GetAsync($"{AmazonSellerConnectEndpoints.GoPath}?state={Uri.EscapeDataString(state)}");

        var response = await browser.GetAsync(
            $"{AmazonSellerConnectEndpoints.ReturnPath}?state={Uri.EscapeDataString(state)}&selling_partner_id={AliceSeller}&spapi_oauth_code=refused-code");
        var page = await response.Content.ReadAsStringAsync();

        Assert.Equal(HttpStatusCode.BadGateway, response.StatusCode);
        Assert.Contains("invalid_grant", page);
        Assert.DoesNotContain("refused-code", page);
        Assert.Null(server.NewStore().Load(server.IdOf(AliceEmail)).Grant);
    }

    [Fact]
    public async Task The_log_in_step_sends_nothing_anywhere_but_Amazon_and_nothing_without_a_sign_in_in_flight()
    {
        await using var server = await ConnectServer.StartAsync();
        var state = server.States.Issue(server.IdOf(AliceEmail));

        // No sign-in in flight in this browser.
        using var cold = server.NewClient();
        var none = await cold.GetAsync(
            $"{AmazonSellerConnectEndpoints.LoginPath}?amazon_callback_uri={Uri.EscapeDataString(Callback)}&amazon_state=x");
        Assert.Equal(HttpStatusCode.BadRequest, none.StatusCode);
        Assert.Null(none.Headers.Location);

        // A sign-in in flight, and a callback that is not Amazon's.
        using var browser = server.NewClient();
        await browser.GetAsync($"{AmazonSellerConnectEndpoints.GoPath}?state={Uri.EscapeDataString(state)}");
        var evil = await browser.GetAsync(
            $"{AmazonSellerConnectEndpoints.LoginPath}?amazon_callback_uri={Uri.EscapeDataString("https://evil.example/collect")}&amazon_state=x");
        Assert.Equal(HttpStatusCode.BadRequest, evil.StatusCode);
        Assert.Null(evil.Headers.Location);
        Assert.DoesNotContain(state, await evil.Content.ReadAsStringAsync());
    }

    // ── Whose grant a request runs on ────────────────────────────────────────────────────────

    [Fact]
    public async Task Each_user_acts_on_their_own_grant_and_never_on_anothers()
    {
        await using var server = await ConnectServer.StartAsync();
        using (var browser = server.NewClient()) await server.ConnectAsync(browser, AliceEmail, AliceSeller, "code-alice");
        using (var browser = server.NewClient()) await server.ConnectAsync(browser, BobEmail, BobSeller, "code-bob");

        using var alice = await server.SignInAsync(AliceEmail);
        using var bob   = await server.SignInAsync(BobEmail);
        using var owner = await server.SignInAsync(OwnerEmail);
        using var carol = await server.SignInAsync(CarolEmail);

        // The same private read, asked by each in turn, several times and interleaved, so a token
        // or a set of options cached for one of them would show up on another.
        for (var round = 0; round < 3; round++)
        {
            foreach (var (client, seller, grant) in new[]
            {
                (alice, AliceSeller,  "Atzr|grant-for-code-alice"),
                (bob,   BobSeller,    "Atzr|grant-for-code-bob"),
                (owner, ServerSeller, ServerGrant),
            })
            {
                server.Amazon.Requests.Clear();
                await client.GetAsync($"{AmazonSellabilityEndpoints.RestrictionsPath}?asin=B08N5WRWNW");

                var request = Assert.Single(server.Amazon.Requests);
                Assert.Contains($"sellerId={seller}", request.Url);
                Assert.Equal($"Atza|for:{grant}", request.AccessToken);
            }
        }

        // Carol connected nothing: she is asked to connect, and nothing is sent on anybody's grant.
        server.Amazon.Requests.Clear();
        var refused = await Json(await carol.GetAsync($"{AmazonSellabilityEndpoints.RestrictionsPath}?asin=B08N5WRWNW"));
        Assert.Equal("not_your_amazon_account", refused.GetProperty("state").GetString());
        Assert.Equal(AmazonAccess.NotConnectedCode, refused.GetProperty("code").GetString());
        Assert.Empty(server.Amazon.Requests);

        var access = await Json(await carol.GetAsync(AmazonAccessEndpoints.AccessPath));
        Assert.False(access.GetProperty("canList").GetBoolean());
        Assert.Equal(AmazonAccess.ConnectState, access.GetProperty("state").GetString());
        Assert.True(access.GetProperty("canConnect").GetBoolean());

        var alicesAccess = await Json(await alice.GetAsync(AmazonAccessEndpoints.AccessPath));
        Assert.Equal("own", alicesAccess.GetProperty("grant").GetString());
        Assert.True(alicesAccess.GetProperty("needsConsent").GetBoolean());
    }

    [Fact]
    public async Task One_users_agreement_and_one_users_listings_are_not_anothers()
    {
        // The OWNER has agreed to production. That agreement is about the owner's account only.
        await using var server = await ConnectServer.StartAsync(ownerConsented: true);
        using (var browser = server.NewClient()) await server.ConnectAsync(browser, AliceEmail, AliceSeller, "code-alice");
        using (var browser = server.NewClient()) await server.ConnectAsync(browser, BobEmail, BobSeller, "code-bob");
        using var alice = await server.SignInAsync(AliceEmail);
        using var bob   = await server.SignInAsync(BobEmail);

        // Alice has not agreed: her submission is not sent, whatever the owner said.
        var blocked = await Json(await alice.PostAsJsonAsync(AmazonSubmitEndpoints.OfferPath, Offer("ALICE-1")));
        Assert.NotEqual("submitted", blocked.GetProperty("state").GetString());
        Assert.DoesNotContain(server.Amazon.Requests, r => r.Method != HttpMethod.Get);

        // Alice agrees. That is recorded on Alice's grant and nowhere else.
        var agreed = await Json(await alice.PostAsJsonAsync(AmazonAccessEndpoints.ConsentPath, new { agree = true }));
        Assert.Equal("agreed", agreed.GetProperty("state").GetString());
        Assert.True(agreed.GetProperty("access").GetProperty("canList").GetBoolean());

        var store = server.NewStore();
        Assert.NotEqual("", store.Load(server.IdOf(AliceEmail)).Grant!.ConsentAt);
        Assert.Equal("", store.Load(server.IdOf(BobEmail)).Grant!.ConsentAt);

        var bobsAccess = await Json(await bob.GetAsync(AmazonAccessEndpoints.AccessPath));
        Assert.True(bobsAccess.GetProperty("needsConsent").GetBoolean());
        Assert.False(bobsAccess.GetProperty("canList").GetBoolean());

        // Alice's submission now goes to ALICE's seller account on ALICE's grant.
        server.Amazon.Requests.Clear();
        var sent = await Json(await alice.PostAsJsonAsync(AmazonSubmitEndpoints.OfferPath, Offer("ALICE-1")));
        Assert.Equal("submitted", sent.GetProperty("state").GetString());
        var put = Assert.Single(server.Amazon.Requests, r => r.Method == HttpMethod.Put);
        Assert.Contains($"/items/{AliceSeller}/ALICE-1", put.Url);
        Assert.Equal("Atza|for:Atzr|grant-for-code-alice", put.AccessToken);
        Assert.DoesNotContain(server.Amazon.Requests, r => r.Url.Contains(BobSeller) || r.Url.Contains(ServerSeller));

        // Bob cannot see it, change it or remove it.
        server.Amazon.Requests.Clear();
        var bobsList = await Json(await bob.GetAsync(AmazonListingsEndpoints.ListPath));
        Assert.DoesNotContain("ALICE-1", bobsList.GetRawText());

        using var price = new HttpRequestMessage(HttpMethod.Patch, AmazonListingsEndpoints.PricePath)
        {
            Content = JsonContent.Create(new { sku = "ALICE-1", price = 1.00 }),
        };
        var changed = await Json(await bob.SendAsync(price));
        Assert.NotEqual("submitted", changed.GetProperty("state").GetString());

        var removed = await Json(await bob.DeleteAsync($"{AmazonListingsEndpoints.ListPath}?sku=ALICE-1"));
        Assert.NotEqual("submitted", removed.GetProperty("state").GetString());
        Assert.DoesNotContain(server.Amazon.Requests, r => r.Method != HttpMethod.Get);
        Assert.DoesNotContain(server.Amazon.Requests, r => r.Url.Contains(AliceSeller));
    }

    [Fact]
    public async Task A_route_that_forgot_the_gate_still_cannot_write_with_the_servers_grant()
    {
        await using var server = await ConnectServer.StartAsync(ownerConsented: true);
        using (var browser = server.NewClient()) await server.ConnectAsync(browser, AliceEmail, AliceSeller, "code-alice");
        using var carol = await server.SignInAsync(CarolEmail);
        using var alice = await server.SignInAsync(AliceEmail);
        using var owner = await server.SignInAsync(OwnerEmail);

        // /test/forgot-the-gate has no gate on it and sends a PUT straight through AmazonService.
        var carols = await Json(await carol.PostAsJsonAsync("/test/forgot-the-gate", new { }));
        Assert.Equal(403, carols.GetProperty("status").GetInt32());
        Assert.Equal("not_your_grant", carols.GetProperty("guard").GetString());
        Assert.Equal("ServerShared", carols.GetProperty("grant").GetString());
        Assert.Empty(server.Amazon.Requests);

        // Alice's goes out on Alice's grant; the owner's on the server's.
        await alice.PostAsJsonAsync("/test/forgot-the-gate", new { });
        Assert.Equal("Atza|for:Atzr|grant-for-code-alice", Assert.Single(server.Amazon.Requests).AccessToken);

        server.Amazon.Requests.Clear();
        await owner.PostAsJsonAsync("/test/forgot-the-gate", new { });
        Assert.Equal($"Atza|for:{ServerGrant}", Assert.Single(server.Amazon.Requests).AccessToken);
    }

    [Fact]
    public async Task Somebody_with_no_grant_keeps_the_public_catalogue_search()
    {
        await using var server = await ConnectServer.StartAsync();
        using var carol = await server.SignInAsync(CarolEmail);

        var response = await carol.GetAsync($"{AmazonCatalogEndpoints.Path}?query=bluetooth+speaker");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var request = Assert.Single(server.Amazon.Requests);
        Assert.Equal(HttpMethod.Get, request.Method);
        Assert.Contains("/catalog/", request.Url);
    }

    // ── Leaving ──────────────────────────────────────────────────────────────────────────────

    [Fact]
    public async Task Disconnecting_removes_only_the_callers_grant()
    {
        await using var server = await ConnectServer.StartAsync();
        using (var browser = server.NewClient()) await server.ConnectAsync(browser, AliceEmail, AliceSeller, "code-alice");
        using (var browser = server.NewClient()) await server.ConnectAsync(browser, BobEmail, BobSeller, "code-bob");
        using var alice = await server.SignInAsync(AliceEmail);
        using var bob   = await server.SignInAsync(BobEmail);

        var answer = await Json(await alice.PostAsJsonAsync(AmazonSellerConnectEndpoints.DisconnectPath, new { }));

        Assert.Equal("disconnected", answer.GetProperty("status").GetString());
        Assert.Equal("not_connected", answer.GetProperty("connection").GetProperty("state").GetString());
        Assert.Null(server.NewStore().ReadStoredText(server.IdOf(AliceEmail)));
        Assert.NotNull(server.NewStore().Load(server.IdOf(BobEmail)).Grant);

        // Alice is back to being asked to connect, and nothing goes out for her.
        server.Amazon.Requests.Clear();
        var refused = await Json(await alice.GetAsync($"{AmazonSellabilityEndpoints.RestrictionsPath}?asin=B08N5WRWNW"));
        Assert.Equal(AmazonAccess.NotConnectedCode, refused.GetProperty("code").GetString());
        Assert.Empty(server.Amazon.Requests);

        // Bob is untouched.
        await bob.GetAsync($"{AmazonSellabilityEndpoints.RestrictionsPath}?asin=B08N5WRWNW");
        Assert.Contains($"sellerId={BobSeller}", Assert.Single(server.Amazon.Requests).Url);

        // A second disconnect has nothing to remove.
        var second = await Json(await alice.PostAsJsonAsync(AmazonSellerConnectEndpoints.DisconnectPath, new { }));
        Assert.Equal("not_connected", second.GetProperty("status").GetString());
    }

    [Fact]
    public async Task Deleting_an_account_removes_its_grant()
    {
        await using var server = await ConnectServer.StartAsync();
        using (var browser = server.NewClient()) await server.ConnectAsync(browser, AliceEmail, AliceSeller, "code-alice");
        using (var browser = server.NewClient()) await server.ConnectAsync(browser, BobEmail, BobSeller, "code-bob");

        var alice = server.IdOf(AliceEmail);
        new AccountDeletion(server.DatabasePath, []).Delete(alice);

        Assert.Null(server.NewStore().ReadStoredText(alice));
        Assert.NotNull(server.NewStore().Load(server.IdOf(BobEmail)).Grant);
    }

    [Fact]
    public async Task A_grant_Amazon_has_revoked_asks_that_user_to_connect_again()
    {
        await using var server = await ConnectServer.StartAsync();
        using (var browser = server.NewClient()) await server.ConnectAsync(browser, AliceEmail, AliceSeller, "code-alice");
        using (var browser = server.NewClient()) await server.ConnectAsync(browser, BobEmail, BobSeller, "code-bob");
        using var alice = await server.SignInAsync(AliceEmail);
        using var bob   = await server.SignInAsync(BobEmail);

        server.Amazon.Revoked.Add("Atzr|grant-for-code-alice");
        await alice.GetAsync($"{AmazonSellabilityEndpoints.RestrictionsPath}?asin=B08N5WRWNW");

        var hers = await Json(await alice.GetAsync(AmazonSellerConnectEndpoints.StatusPath));
        Assert.Equal("needs_reconnect", hers.GetProperty("state").GetString());
        Assert.True(hers.GetProperty("needsReconnect").GetBoolean());
        Assert.Empty(server.Amazon.Requests);

        var his = await Json(await bob.GetAsync(AmazonSellerConnectEndpoints.StatusPath));
        Assert.Equal("connected", his.GetProperty("state").GetString());
    }

    [Fact]
    public void A_row_that_will_not_decrypt_is_no_grant()
    {
        var path = Path.Combine(Path.GetTempPath(), "ing-amazon-connect", Guid.NewGuid().ToString("N") + ".db");
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        try
        {
            new AmazonSellerGrantStore(path, CredentialCipher.FromKeyMaterial("the-key-the-row-was-written-with-01"))
                .Save(7, new AmazonSellerGrant("Atzr|Theirs", "ATHEIRS", "2026-12-22T00:00:00Z"));

            var other = new AmazonSellerGrantStore(path, CredentialCipher.FromKeyMaterial("a-different-key-altogether-0000002")).Load(7);

            Assert.Null(other.Grant);
            Assert.True(other.Unreadable);
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            try { File.Delete(path); } catch { /* a temp file */ }
        }
    }

    // ── The server under test ────────────────────────────────────────────────────────────────

    private static async Task<JsonElement> Json(HttpResponseMessage response) =>
        await response.Content.ReadFromJsonAsync<JsonElement>();

    private sealed record Sent(HttpMethod Method, string Url, string AccessToken);

    /// <summary>Login with Amazon and the Selling Partner API, as one stub.</summary>
    private sealed class StubAmazon : HttpMessageHandler
    {
        public List<Sent> Requests { get; } = [];

        /// <summary>The form fields of every authorization-code exchange.</summary>
        public List<Dictionary<string, string>> Exchanges { get; } = [];

        /// <summary>Refresh tokens the stub answers <c>invalid_grant</c> for.</summary>
        public HashSet<string> Revoked { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var url = request.RequestUri!.AbsoluteUri;

            if (url.StartsWith(AmazonEndpoints.LwaTokenUrl, StringComparison.Ordinal))
            {
                var parsed = HttpUtility.ParseQueryString(await request.Content!.ReadAsStringAsync(cancellationToken));
                var form   = parsed.AllKeys.ToDictionary(key => key!, key => parsed[key]!);

                if (form["grant_type"] == "authorization_code")
                {
                    Exchanges.Add(form);
                    return form["code"] == "refused-code"
                        ? Reply(HttpStatusCode.BadRequest, """{"error":"invalid_grant","error_description":"The code refused-code has expired"}""")
                        : Reply(HttpStatusCode.OK,
                            $$"""{"access_token":"Atza|first","refresh_token":"Atzr|grant-for-{{form["code"]}}","token_type":"bearer","expires_in":3600}""");
                }

                var refresh = form["refresh_token"];
                return Revoked.Contains(refresh)
                    ? Reply(HttpStatusCode.BadRequest, """{"error":"invalid_grant"}""")
                    : Reply(HttpStatusCode.OK, $$"""{"access_token":"Atza|for:{{refresh}}","token_type":"bearer","expires_in":3600}""");
            }

            Requests.Add(new Sent(request.Method, url,
                request.Headers.TryGetValues("x-amz-access-token", out var token) ? token.Single() : ""));

            return Reply(HttpStatusCode.OK, request.Method == HttpMethod.Get
                ? "{}"
                : """{"sku":"ALICE-1","status":"ACCEPTED","submissionId":"7b1e4f92","issues":[]}""");
        }

        private static HttpResponseMessage Reply(HttpStatusCode status, string body) =>
            new(status) { Content = new StringContent(body, Encoding.UTF8, "application/json") };
    }

    private sealed class StubFactory(StubAmazon handler) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(handler, disposeHandler: false);
    }

    private sealed class ConnectServer(WebApplication app, string root, StubAmazon amazon) : IAsyncDisposable
    {
        private const string EncryptionKey = "a-test-only-encryption-key-of-sufficient-length";
        private readonly List<HttpClient> _clients = [];

        public StubAmazon Amazon => amazon;
        public AmazonConnectState States => app.Services.GetRequiredService<AmazonConnectState>();
        public string DatabasePath => app.Services.GetRequiredService<ListingDatabase>().DatabasePath;

        /// <summary>A second store on the same file and key: what is really in the database.</summary>
        public AmazonSellerGrantStore NewStore() => new(DatabasePath, CredentialCipher.FromKeyMaterial(EncryptionKey));

        public long IdOf(string email) => app.Services.GetRequiredService<UserStore>().FindByEmail(email)!.Id;

        public bool TableExists(string name)
        {
            using var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = DatabasePath }.ToString());
            connection.Open();
            using var command = connection.CreateCommand();
            command.CommandText = "SELECT 1 FROM sqlite_master WHERE type = 'table' AND name = @name;";
            command.Parameters.AddWithValue("@name", name);
            return command.ExecuteScalar() is not null;
        }

        /// <summary>Every text value in the grants table, as stored.</summary>
        public string DatabaseText()
        {
            using var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = DatabasePath }.ToString());
            connection.Open();
            using var command = connection.CreateCommand();
            command.CommandText = "SELECT group_concat(grant_data || updated_at, char(10)) FROM amazon_seller_grants;";
            return command.ExecuteScalar() as string ?? "";
        }

        /// <summary>Walks one user through the whole sign-in in <paramref name="browser"/>. Returns the address Amazon came back on.</summary>
        public async Task<string> ConnectAsync(HttpClient browser, string email, string seller, string code)
        {
            using var user = await SignInAsync(email);
            var start = await Json(await user.PostAsJsonAsync(AmazonSellerConnectEndpoints.StartPath, new { }));
            var open  = new Uri(start.GetProperty("url").GetString()!);
            var state = HttpUtility.ParseQueryString(open.Query)["state"]!;

            Assert.Equal(HttpStatusCode.Redirect, (await browser.GetAsync(open.PathAndQuery)).StatusCode);

            var link = $"{AmazonSellerConnectEndpoints.ReturnPath}?state={Uri.EscapeDataString(state)}" +
                       $"&selling_partner_id={seller}&spapi_oauth_code={code}";
            Assert.Equal(HttpStatusCode.OK, (await browser.GetAsync(link)).StatusCode);
            return link;
        }

        public static async Task<ConnectServer> StartAsync(
            bool enabled = true, bool ownerConsented = false, string applicationId = "amzn1.sp.solution.stub")
        {
            var root = Path.Combine(Path.GetTempPath(), "ing-amazon-connect", Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(root);

            var settings = new Dictionary<string, string?>
            {
                [CredentialCipher.KeySetting]         = EncryptionKey,
                ["Credentials:AmazonClientId"]        = "amzn1.application-oa2-client.stub",
                ["Credentials:AmazonClientSecret"]    = "amzn1.oa2-cs.v1.NotARealSecret",
                ["Credentials:AmazonRefreshToken"]    = ServerGrant,
                ["Credentials:AmazonMarketplaceId"]   = "ATVPDKIKX0DER",
                ["Credentials:AmazonSellerId"]        = ServerSeller,
                ["Credentials:AmazonSandbox"]         = "false",
                [AmazonAccessOptions.OwnerSetting]    = "1",
                [AmazonSellerConnectOptions.EnabledSetting]       = enabled ? "true" : null,
                [AmazonSellerConnectOptions.ApplicationIdSetting] = applicationId,
                [AmazonSellerConnectOptions.RedirectUriSetting]   = RedirectUri,
            };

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

            var amazon = new StubAmazon();
            builder.Services.AddSingleton<IHttpClientFactory>(new StubFactory(amazon));
            AmazonAccess.AddAmazon(builder, hosted: true);
            builder.Services.AddSingleton<AmazonService>();
            builder.Services.AddSingleton<AmazonCatalogService>();
            builder.Services.AddSingleton<AmazonSellabilityService>();
            builder.Services.AddSingleton(new AmazonSchemaCache(Path.Combine(root, "schemas")));
            builder.Services.AddSingleton<AmazonProductTypeService>();
            builder.Services.AddSingleton<AmazonListingSubmitService>();
            builder.Services.AddSingleton<AmazonListingStore>();
            builder.Services.AddSingleton<AmazonListingsService>();

            var app = builder.Build();
            HostedAuth.UseSignedInUser(app, hosted: true);
            HostedAuth.RequireSignIn(app, hosted: true);
            HostedAuth.MapAccountEndpoints(app, hosted: true);

            AmazonSubmitEndpoints.Map(app);
            AmazonAccessEndpoints.Map(app);
            AmazonCatalogEndpoints.Map(app);
            AmazonSellabilityEndpoints.Map(app);
            AmazonListingsEndpoints.Map(app);
            AmazonSellerConnectEndpoints.Map(app);

            // A route with no gate on it, which writes. What it would take for somebody to get this wrong.
            app.MapPost("/test/forgot-the-gate", async (AmazonService service) =>
            {
                using var response = await service.SendAsync(HttpMethod.Put, "/listings/2021-08-01/items/SOMEBODY/SKU-1");
                return Results.Ok(new
                {
                    status = (int)response.StatusCode,
                    guard  = AmazonSubmitGuard.Check(service.Options)?.Code,
                    grant  = service.Options.Grant.ToString(),
                });
            });

            // The caller's own action log, as text.
            app.MapGet("/test/log", (ActionLog log) =>
                Results.Text(string.Join("\n", log.Recent().Select(entry => JsonSerializer.Serialize(entry)))));

            await app.StartAsync();

            var server = new ConnectServer(app, root, amazon);

            var users = app.Services.GetRequiredService<UserStore>();
            foreach (var email in new[] { OwnerEmail, AliceEmail, BobEmail, CarolEmail })
                Assert.True(users.Create(email, Password, email.Split('@')[0]).Succeeded);
            Assert.Equal(1, users.FindByEmail(OwnerEmail)!.Id);

            if (ownerConsented) app.Services.GetRequiredService<IAmazonConsent>().Record(agree: true, userId: 1);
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
