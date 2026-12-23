using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using ING_eBay_AutoLister.Models;
using ING_eBay_AutoLister.Services;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace ING_eBay_AutoLister.Tests;

/// <summary>
/// Every Amazon route the engine maps, walked from the endpoint table of a host that maps exactly
/// what Program.cs maps.
/// </summary>
/// <remarks>
/// <para>
/// Three things are proven for each route that touches a seller's own Amazon account: a signed-in
/// user who is not the owner is refused with nothing sent to Amazon and nothing stored; somebody
/// signed out is refused; and, where the route can cause a write to Amazon, the owner is refused on
/// production settings until the production agreement is recorded.
/// </para>
/// <para>
/// A route added later has to be written into <see cref="SellerPrivate"/> or <see cref="Open"/>
/// here, with its reason, or <see cref="Every_Amazon_route_is_listed_here_as_seller_private_or_as_open_for_a_stated_reason"/>
/// fails. A new <c>Amazon…Map(app)</c> line in Program.cs has to be added to <see cref="Mappers"/>,
/// or <see cref="Program_maps_the_mappers_this_audit_walks_and_no_Amazon_route_of_its_own"/> fails.
/// </para>
/// </remarks>
public class AmazonRouteAuditTests
{
    private const string Password = "correct horse battery staple 42";
    private const string OwnerEmail = "owner@example.com";
    private const string OtherEmail = "stranger@example.com";
    private const string Sku = "ING-TEST-001";
    private const string EbayItem = "256123456789";
    private const string Refusal = "not available on this account";

    private const string Accepted = """{"sku":"ING-TEST-001","status":"ACCEPTED","submissionId":"7b1e4f92","issues":[]}""";

    // ── The mappers Program.cs calls ─────────────────────────────────────────────────────────

    /// <summary>Every <c>Amazon…Map(app)</c> line in Program.cs, by class name.</summary>
    private static readonly (string Class, Action<WebApplication> Map)[] Mappers =
    [
        (nameof(AmazonConnectPage),            AmazonConnectPage.Map),
        (nameof(AmazonStatusEndpoint),         AmazonStatusEndpoint.Map),
        (nameof(AmazonProductTypeEndpoints),   AmazonProductTypeEndpoints.Map),
        (nameof(AmazonListingFillEndpoints),   AmazonListingFillEndpoints.Map),
        (nameof(AmazonSubmitEndpoints),        AmazonSubmitEndpoints.Map),
        (nameof(AmazonProductForm),            AmazonProductForm.Map),
        (nameof(AmazonPhotoLinkEndpoints),     AmazonPhotoLinkEndpoints.Map),
        (nameof(AmazonAccessEndpoints),        AmazonAccessEndpoints.Map),
        (nameof(AmazonCatalogEndpoints),       AmazonCatalogEndpoints.Map),
        (nameof(AmazonSellabilityEndpoints),   AmazonSellabilityEndpoints.Map),
        (nameof(AmazonListingsEndpoints),      AmazonListingsEndpoints.Map),
        (nameof(AmazonStockSyncEndpoints),     AmazonStockSyncEndpoints.Map),
        (nameof(AmazonSellerConnectEndpoints), AmazonSellerConnectEndpoints.Map),
    ];

    // ── The two lists ────────────────────────────────────────────────────────────────────────

    /// <summary>
    /// Routes that read or change something belonging to one seller's Amazon account. Each must
    /// carry the owner gate (<c>.AmazonOwnerOnly()</c>).
    /// </summary>
    /// <remarks>
    /// The second column is what the route does once the gate lets a caller through:
    /// <c>read</c> asks Amazon or this engine's record and changes nothing on Amazon;
    /// <c>amazon-write</c> can send a PUT, PATCH or DELETE to Amazon and so also needs the
    /// production agreement; <c>local-write</c> changes only this engine's own record.
    /// </remarks>
    private static readonly (string Route, string Does)[] SellerPrivate =
    [
        ("GET /amazon",                                         "read"),          // the owner's Amazon page: connection state and the agreement
        ("GET /api/amazon/status",                              "read"),          // whether Amazon issues a token for the configured connection
        ("GET /api/amazon/product-types",                       "read"),          // Definitions API, on the seller's grant
        ("GET /api/amazon/product-types/{productType}",         "read"),
        ("GET /api/amazon/product-types/{productType}/report",  "read"),
        ("POST /api/amazon/listing-fill",                       "read"),          // builds a payload, sends nothing
        ("POST /api/amazon/listing-fill/report",                "read"),
        ("POST /api/amazon/product-form",                       "read"),
        ("GET /api/amazon/product-form/types",                  "read"),
        ("GET /api/amazon/restrictions",                        "read"),          // may this seller list this product
        ("GET /api/amazon/fees",                                "read"),          // a POST to Amazon's fee estimate; changes nothing there
        ("GET /api/amazon/listing-state",                       "read"),          // what Amazon has at a SKU; updates this engine's record of it
        ("GET /api/amazon/listing-state/report",                "read"),
        ("GET /api/amazon/listings",                            "read"),
        ("GET /api/amazon/sales",                               "read"),          // this engine's record only
        ("GET /api/amazon/stock-sync",                          "read"),
        ("GET /api/amazon/links",                               "read"),
        ("POST /api/amazon/offer",                              "amazon-write"),  // PUT a listing
        ("POST /api/amazon/offer/report",                       "amazon-write"),  // the same submission, answered as text
        ("POST /api/amazon/product",                            "amazon-write"),  // PUT a new product
        ("PATCH /api/amazon/listings/price",                    "amazon-write"),
        ("PATCH /api/amazon/listings/quantity",                 "amazon-write"),
        ("DELETE /api/amazon/listings",                         "amazon-write"),
        ("POST /api/amazon/sales/refresh",                      "amazon-write"),  // reads orders; with the stock sync on, an eBay sale lowers the Amazon quantity
        ("POST /api/amazon/consent",                            "local-write"),   // records or withdraws the production agreement
        ("POST /api/amazon/photos",                             "local-write"),   // stores a public copy of a photo
        ("POST /api/amazon/listings/forget",                    "local-write"),
        ("POST /api/amazon/stock-sync",                         "local-write"),   // the switch
        ("POST /api/amazon/links",                              "local-write"),
    ];

    /// <summary>Routes that are deliberately not behind the owner gate, each with the reason.</summary>
    private static readonly (string Route, bool SignedOut, string Why)[] Open =
    [
        ("GET /api/amazon/access", false,
            "Any signed-in user asks whether they may list. Anybody but the owner is told only that the account is not theirs."),
        ("GET /api/amazon/catalog", false,
            "Any signed-in user searches Amazon's public catalogue. GET only on a read-only share of the connection; per-user allowance and a shared cache."),
        ("GET /api/amazon/connect/status", false,
            "Any signed-in user reads their own connection and nobody else's. 'not_available' while Amazon:SellerConnect is off."),
        ("POST /api/amazon/connect/start", false,
            "Any signed-in user starts their own Seller Central sign-in. 'not_available' while Amazon:SellerConnect is off."),
        ("POST /api/amazon/connect/disconnect", false,
            "Any signed-in user removes their own stored grant, and only their own. Sends nothing to Amazon."),
        ("GET /api/amazon/connect/go", true,
            "Loaded by the seller's browser, which has no session here. Closed by a state this server signed; 404 while the setting is off."),
        ("GET /api/amazon/connect/login", true,
            "Amazon's log-in hop. Redirects only to Amazon and only with a sign-in in flight; 404 while the setting is off."),
        ("GET /api/amazon/connect/return", true,
            "Amazon's redirect. Needs a signed, unused state equal to the cookie the same browser set out with; 404 while the setting is off."),
        ("GET /amazon-photo/{name?}", true,
            "Amazon downloads a product photo with no session. The 64-hex name is the credential; only a stored JPEG or PNG is served."),
        ("HEAD /amazon-photo/{name?}", true,
            "The same photo, headers only."),
    ];

    public static TheoryData<string, string> SellerPrivateRoutes()
    {
        var data = new TheoryData<string, string>();
        foreach (var (route, _) in SellerPrivate)
        {
            var parts = route.Split(' ');
            data.Add(parts[0], parts[1]);
        }
        return data;
    }

    // ── 1. The table itself ──────────────────────────────────────────────────────────────────

    [Fact]
    public async Task Every_Amazon_route_is_listed_here_as_seller_private_or_as_open_for_a_stated_reason()
    {
        await using var server = await AuditServer.StartAsync();

        var mapped = server.AmazonEndpoints();
        Assert.NotEmpty(mapped);

        var gated = SellerPrivate.Select(r => r.Route).ToHashSet(StringComparer.Ordinal);
        var open  = Open.ToDictionary(r => r.Route, r => r, StringComparer.Ordinal);
        Assert.Empty(gated.Intersect(open.Keys));
        Assert.All(Open, r => Assert.True(r.Why.Length > 20, $"{r.Route} is open without a reason."));

        foreach (var (route, endpoint) in mapped)
        {
            var hasGate   = endpoint.Metadata.GetMetadata<AmazonAccess.OwnerGate>() is not null;
            var anonymous = endpoint.Metadata.GetMetadata<IAllowAnonymous>() is not null;

            if (gated.Contains(route))
            {
                Assert.True(hasGate, $"{route} is listed as seller-private and does not carry .AmazonOwnerOnly().");
                Assert.False(anonymous, $"{route} is seller-private and is open without sign-in.");
            }
            else if (open.TryGetValue(route, out var listed))
            {
                Assert.False(hasGate, $"{route} is listed as open and carries the owner gate. Move it to the seller-private list.");
                Assert.True(anonymous == listed.SignedOut,
                    $"{route}: open without sign-in is {anonymous}, the list says {listed.SignedOut}.");
            }
            else
            {
                Assert.Fail($"{route} is mapped and is on neither list. Decide whether it is seller-private " +
                            "(add .AmazonOwnerOnly() and list it) or open (list it with the reason).");
            }
        }

        // And nothing is listed that is no longer mapped: a stale row proves nothing.
        var routes = mapped.Select(m => m.Route).ToHashSet(StringComparer.Ordinal);
        Assert.All(gated.Concat(open.Keys), route => Assert.True(routes.Contains(route), $"{route} is listed and is not mapped."));
    }

    [Fact]
    public void Program_maps_the_mappers_this_audit_walks_and_no_Amazon_route_of_its_own()
    {
        var program = ReadSource("Program.cs");

        var called = Regex.Matches(program, @"^\s*(Amazon\w+)\.Map\(app\);", RegexOptions.Multiline)
            .Select(m => m.Groups[1].Value).Order(StringComparer.Ordinal).ToList();
        Assert.Equal(Mappers.Select(m => m.Class).Order(StringComparer.Ordinal), called);

        // No Amazon route is written out anywhere but in the Amazon mappers, where the walk sees it.
        var literal = new Regex(@"Map(Get|Post|Put|Patch|Delete|Methods)\(\s*""/(api/)?amazon", RegexOptions.IgnoreCase);
        Assert.DoesNotMatch(literal, program);
        foreach (var file in Directory.GetFiles(Path.Combine(RepoRoot(), "ING eBay AutoLister", "Services"), "*.cs")
                     .Where(f => !Path.GetFileName(f).StartsWith("Amazon", StringComparison.Ordinal)))
            Assert.False(literal.IsMatch(File.ReadAllText(file)), $"{Path.GetFileName(file)} maps an Amazon route outside the Amazon mappers.");
    }

    /// <summary>The three places Program.cs itself touches Amazon, each in the order that keeps it safe.</summary>
    [Fact]
    public void The_Amazon_lines_inside_Program_cs_routes_are_where_they_have_to_be()
    {
        var program = ReadSource("Program.cs");

        // /api/setup/save: the Amazon fields are refused or taken off before anything is saved.
        var save = Handler(program, "app.MapPost(\"/api/setup/save\"");
        var asked = save.IndexOf("AmazonAccess.OnSetupSave(body, http)", StringComparison.Ordinal);
        Assert.True(asked >= 0, "/api/setup/save no longer asks AmazonAccess.OnSetupSave.");
        Assert.True(save.IndexOf("store.Save(body)", StringComparison.Ordinal) > asked, "/api/setup/save saves before it asks.");

        // /api/earnings/import: the stock sync runs through the one method that asks the gate first.
        var import = Handler(program, "app.MapPost(\"/api/earnings/import\"");
        Assert.Contains("AmazonStockSyncEndpoints.AfterEbayImportAsync(http, ct)", import);
        Assert.DoesNotContain("StockSyncService", import);

        // Market prices: the only Amazon service the route is handed is the read-only price lookup.
        var comps = Handler(program, "app.MapGet(\"/api/sold-comps\"");
        Assert.Contains("AmazonPriceService amazonPrices", comps);
        foreach (var writer in new[] { "AmazonListingSubmitService", "AmazonListingsService", "StockSyncService", "AmazonService " })
            Assert.DoesNotContain(writer, comps);

        // And nothing else in Program.cs is handed a service that can write to Amazon.
        var routes = program[program.IndexOf("var app = builder.Build();", StringComparison.Ordinal)..];
        foreach (var writer in new[] { "AmazonListingSubmitService", "AmazonListingsService", "StockSyncService", "AmazonSalesService" })
            Assert.DoesNotContain(writer, routes);
    }

    // ── 2. Somebody who is not the owner, and somebody who is signed out ─────────────────────

    [Theory]
    [MemberData(nameof(SellerPrivateRoutes))]
    public async Task A_signed_in_non_owner_is_refused_on_every_seller_private_route_and_nothing_is_sent_or_stored(string method, string pattern)
    {
        // The owner has agreed to production, has a listing on record linked to an eBay item, and
        // the stub would accept anything: only the gate stands between the stranger and all of it.
        await using var server = await AuditServer.StartAsync(consented: true, answers: Enumerable.Repeat(Accepted, 6).ToArray());
        server.SeedOwnerListing();
        var before = server.Snapshot();

        using var stranger = await server.SignInAsync(OtherEmail);
        using var request = Request(method, pattern);
        var response = await stranger.SendAsync(request);
        var body = await response.Content.ReadAsStringAsync();

        Assert.Contains(Refusal, body, StringComparison.Ordinal);
        Assert.Empty(server.World.Requests);          // nothing to Amazon, nothing to any other site
        Assert.Equal(0, server.World.TokenRequests);  // not even a token was asked for
        Assert.Equal(before, server.Snapshot());      // the agreement, the switch, the record, the link, the photo folder

        // Nothing of the owner's is in the answer.
        foreach (var secret in new[] { Sku, EbayItem, "A1SELLERTOKEN", "amzn1.application", "MacBook" })
            if (!pattern.Contains(secret, StringComparison.Ordinal))
                Assert.DoesNotContain(secret, body, StringComparison.Ordinal);
    }

    [Theory]
    [MemberData(nameof(SellerPrivateRoutes))]
    public async Task Nobody_signed_out_reaches_a_seller_private_route(string method, string pattern)
    {
        await using var server = await AuditServer.StartAsync(consented: true, answers: Enumerable.Repeat(Accepted, 6).ToArray());
        server.SeedOwnerListing();
        var before = server.Snapshot();

        using var nobody = server.NewClient();
        using var request = Request(method, pattern);
        var response = await nobody.SendAsync(request);
        var body = await response.Content.ReadAsStringAsync();

        // An API call is 401 (or 403 when the antiforgery check answers first); the page is sent to the sign-in.
        Assert.True(response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden or HttpStatusCode.Redirect,
            $"{method} {pattern} answered {(int)response.StatusCode} to somebody signed out.");
        foreach (var secret in new[] { Sku, EbayItem, "A1SELLERTOKEN", "Running now", "submissionId" })
            Assert.DoesNotContain(secret, body, StringComparison.Ordinal);

        Assert.Empty(server.World.Requests);
        Assert.Equal(0, server.World.TokenRequests);
        Assert.Equal(before, server.Snapshot());
    }

    [Fact]
    public async Task The_open_routes_that_need_a_sign_in_refuse_somebody_signed_out()
    {
        await using var server = await AuditServer.StartAsync(consented: true, answers: [Accepted]);
        using var nobody = server.NewClient();

        foreach (var (route, _, _) in Open.Where(r => !r.SignedOut))
        {
            var parts = route.Split(' ');
            using var request = Request(parts[0], parts[1]);
            var response = await nobody.SendAsync(request);
            Assert.True(response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden,
                $"{route} answered {(int)response.StatusCode} to somebody signed out.");
        }

        Assert.Empty(server.World.Requests);
        Assert.Equal(0, server.World.TokenRequests);
    }

    [Fact]
    public async Task The_open_routes_tell_a_non_owner_nothing_about_the_owners_account_and_store_nothing()
    {
        await using var server = await AuditServer.StartAsync(consented: true, answers: ["""{"items":[]}"""]);
        server.SeedOwnerListing();
        var before = server.Snapshot();
        using var stranger = await server.SignInAsync(OtherEmail);

        var access = await stranger.GetFromJsonAsync<JsonElement>(AmazonAccessEndpoints.AccessPath);
        Assert.False(access.GetProperty("canList").GetBoolean());
        Assert.False(access.GetProperty("configured").GetBoolean());
        Assert.Equal(JsonValueKind.Null, access.GetProperty("consentAt").ValueKind);

        var status = await stranger.GetFromJsonAsync<JsonElement>(AmazonSellerConnectEndpoints.StatusPath);
        Assert.Equal("not_available", status.GetProperty("state").GetString());
        Assert.Equal("", status.GetProperty("sellerId").GetString());

        var start = await (await stranger.PostAsync(AmazonSellerConnectEndpoints.StartPath, null)).Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal("not_available", start.GetProperty("status").GetString());
        Assert.Equal("", start.GetProperty("url").GetString());

        var disconnect = await (await stranger.PostAsync(AmazonSellerConnectEndpoints.DisconnectPath, null)).Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal("not_connected", disconnect.GetProperty("status").GetString());

        // The three browser hops are closed while the setting is off, and an unknown photo name is a 404.
        using var nobody = server.NewClient();
        foreach (var path in new[]
                 {
                     AmazonSellerConnectEndpoints.GoPath + "?state=x", AmazonSellerConnectEndpoints.LoginPath,
                     AmazonSellerConnectEndpoints.ReturnPath + "?state=x&selling_partner_id=A1SELLERTOKEN&spapi_oauth_code=c",
                     "/amazon-photo/" + new string('0', 64) + ".jpg", "/amazon-photo/",
                 })
            Assert.Equal(HttpStatusCode.NotFound, (await nobody.GetAsync(path)).StatusCode);

        // The catalogue search is the one of these that asks Amazon, and it only reads.
        var catalog = await stranger.GetFromJsonAsync<JsonElement>("/api/amazon/catalog?query=sony+headphones");
        Assert.Equal("none", catalog.GetProperty("status").GetString());
        Assert.Equal(HttpMethod.Get, Assert.Single(server.World.Requests).Method);

        Assert.Equal(before, server.Snapshot());
    }

    // ── 3. The owner, before agreeing to production ──────────────────────────────────────────

    [Theory]
    [InlineData("POST",   "/api/amazon/offer")]
    [InlineData("POST",   "/api/amazon/offer/report")]
    [InlineData("POST",   "/api/amazon/product")]
    [InlineData("PATCH",  "/api/amazon/listings/price")]
    [InlineData("PATCH",  "/api/amazon/listings/quantity")]
    [InlineData("DELETE", "/api/amazon/listings")]
    public async Task Without_the_production_agreement_the_owner_is_refused_on_every_route_that_writes_and_nothing_reaches_Amazon(string method, string pattern)
    {
        // Production settings, a complete connection, a listing on record, a stub that would accept.
        await using var server = await AuditServer.StartAsync(consented: false, answers: Enumerable.Repeat(Accepted, 6).ToArray());
        server.SeedOwnerListing();
        var before = server.Snapshot();
        using var owner = await server.SignInAsync(OwnerEmail);

        using var request = Request(method, pattern);
        var response = await owner.SendAsync(request);
        var body = await response.Content.ReadAsStringAsync();

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.DoesNotContain(Refusal, body, StringComparison.Ordinal);   // it is the owner: past the gate
        if (pattern.EndsWith("/report", StringComparison.Ordinal))
            Assert.Contains("Nobody has agreed to", body, StringComparison.Ordinal);
        else
        {
            var answer = JsonDocument.Parse(body).RootElement;
            Assert.Equal(AmazonSubmissionState.NotConfigured, answer.GetProperty("state").GetString());
            Assert.False(answer.GetProperty("awaitingAmazon").GetBoolean());
            Assert.Contains("Nobody has agreed to", answer.GetProperty("headline").GetString(), StringComparison.Ordinal);
        }

        // Not a read, not a token, nothing: refused before any request was made.
        Assert.Empty(server.World.Requests);
        Assert.Equal(0, server.World.TokenRequests);
        Assert.Equal(before, server.Snapshot());
        Assert.Equal("", server.Consent.At);
    }

    /// <summary>
    /// The same six requests with the agreement recorded each send exactly one write to the stub.
    /// Without this the test above could pass because the request was malformed.
    /// </summary>
    [Theory]
    [InlineData("POST",   "/api/amazon/offer",               "PUT")]
    [InlineData("POST",   "/api/amazon/offer/report",        "PUT")]
    [InlineData("PATCH",  "/api/amazon/listings/price",      "PATCH")]
    [InlineData("PATCH",  "/api/amazon/listings/quantity",   "PATCH")]
    [InlineData("DELETE", "/api/amazon/listings",            "DELETE")]
    public async Task With_the_agreement_the_same_request_is_one_write_to_the_stub(string method, string pattern, string sent)
    {
        await using var server = await AuditServer.StartAsync(consented: true, answers: Enumerable.Repeat(Accepted, 6).ToArray());
        server.SeedOwnerListing();
        using var owner = await server.SignInAsync(OwnerEmail);

        using var request = Request(method, pattern);
        Assert.Equal(HttpStatusCode.OK, (await owner.SendAsync(request)).StatusCode);

        Assert.Equal(sent, Assert.Single(server.World.Requests).Method.Method);
    }

    [Theory]
    [InlineData("/api/amazon/sales/refresh")]
    [InlineData(AuditServer.ImportPath)]
    public async Task With_the_stock_sync_on_and_no_production_agreement_an_eBay_sale_changes_nothing_on_Amazon(string path)
    {
        await using var server = await AuditServer.StartAsync(consented: false, answers: Enumerable.Repeat(Accepted, 6).ToArray());
        server.SeedOwnerListing();
        server.Sales.SetSyncEnabled(1, true);
        using var owner = await server.SignInAsync(OwnerEmail);
        await owner.PostAsync(AuditServer.SoldOnEbayPath, null);   // the eBay sale of the linked item is on record

        var response = await owner.PostAsync(path, null);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);

        // The sale was decided, the change was refused, and no write left the engine.
        var decided = Assert.Single(server.Sales.Events(1));
        Assert.Equal((StockSyncDecision.Ebay, StockSyncDecision.SetQuantity, StockSyncService.Failed), (decided.Source, decided.Action, decided.Outcome));
        Assert.All(server.World.Requests, r => Assert.Equal(HttpMethod.Get, r.Method));   // the orders read, on the refresh route
        Assert.Equal("", server.Listings.Find(1, Sku)!.PendingKind);
        Assert.Equal(3, server.Listings.Find(1, Sku)!.Quantity);
        Assert.Equal("", server.Consent.At);
        Assert.Empty(server.Ebay.Calls);
    }

    [Theory]
    [InlineData("/api/amazon/sales/refresh")]
    [InlineData(AuditServer.ImportPath)]
    public async Task With_the_stock_sync_on_and_the_agreement_the_same_eBay_sale_is_one_quantity_change_to_the_stub(string path)
    {
        // The other half of the test above: the same set-up does write once the owner has agreed.
        var answers = path == AuditServer.ImportPath ? new[] { Accepted } : ["""{"payload":{"Orders":[]}}""", Accepted];
        await using var server = await AuditServer.StartAsync(consented: true, answers: answers);
        server.SeedOwnerListing();
        server.Sales.SetSyncEnabled(1, true);
        using var owner = await server.SignInAsync(OwnerEmail);
        await owner.PostAsync(AuditServer.SoldOnEbayPath, null);

        Assert.Equal(HttpStatusCode.OK, (await owner.PostAsync(path, null)).StatusCode);

        var write = Assert.Single(server.World.Requests, r => r.Method != HttpMethod.Get);
        Assert.Equal(HttpMethod.Patch, write.Method);
        Assert.Contains("\"quantity\":2", write.Body.Replace(" ", ""), StringComparison.Ordinal);
        Assert.Equal(StockSyncService.Sent, Assert.Single(server.Sales.Events(1)).Outcome);
    }

    [Fact]
    public async Task With_the_stock_sync_off_an_eBay_sale_sends_nothing_even_with_the_agreement()
    {
        await using var server = await AuditServer.StartAsync(consented: true, answers: [Accepted]);
        server.SeedOwnerListing();
        using var owner = await server.SignInAsync(OwnerEmail);
        await owner.PostAsync(AuditServer.SoldOnEbayPath, null);

        Assert.Equal(HttpStatusCode.OK, (await owner.PostAsync(AuditServer.ImportPath, null)).StatusCode);

        Assert.Equal(StockSyncService.Off, Assert.Single(server.Sales.Events(1)).Outcome);
        Assert.Empty(server.World.Requests);
    }

    [Fact]
    public async Task The_eBay_import_hook_does_nothing_for_somebody_who_is_not_the_owner()
    {
        // The owner's sync is on and agreed. A stranger's eBay import must not run it, for them or for the owner.
        await using var server = await AuditServer.StartAsync(consented: true, answers: [Accepted]);
        server.SeedOwnerListing();
        server.Sales.SetSyncEnabled(1, true);
        var before = server.Snapshot();
        using var stranger = await server.SignInAsync(OtherEmail);
        await stranger.PostAsync(AuditServer.SoldOnEbayPath, null);

        Assert.Equal(HttpStatusCode.OK, (await stranger.PostAsync(AuditServer.ImportPath, null)).StatusCode);

        Assert.Empty(server.World.Requests);
        Assert.Empty(server.Sales.Events(1));
        Assert.Empty(server.Sales.Events(server.StrangerId));
        Assert.Equal(before, server.Snapshot());
    }

    // ── 4. The per-user allowance on the reads that ask Amazon, and the catalogue cache ──────

    [Fact]
    public void One_user_gets_a_burst_of_five_and_then_one_more_a_second()
    {
        var now = new DateTimeOffset(2026, 12, 23, 12, 0, 0, TimeSpan.Zero);
        var throttle = new AmazonReadThrottle { Clock = () => now };

        Assert.Equal(5, AmazonReadThrottle.Burst);
        Assert.Equal(TimeSpan.FromSeconds(1), AmazonReadThrottle.Refill);

        for (var i = 0; i < 5; i++) Assert.True(throttle.TryTake(7, "fees"), $"request {i + 1} of the burst");
        Assert.False(throttle.TryTake(7, "fees"));

        // Counted per user and per route: neither another user nor another route is affected.
        Assert.True(throttle.TryTake(8, "fees"));
        Assert.True(throttle.TryTake(7, "restrictions"));

        now = now.AddMilliseconds(999);
        Assert.False(throttle.TryTake(7, "fees"));
        now = now.AddMilliseconds(1);
        Assert.True(throttle.TryTake(7, "fees"));
        Assert.False(throttle.TryTake(7, "fees"));

        // A long rest earns the burst back and no more than the burst.
        now = now.AddHours(1);
        for (var i = 0; i < 5; i++) Assert.True(throttle.TryTake(7, "fees"));
        Assert.False(throttle.TryTake(7, "fees"));
    }

    [Fact]
    public void A_catalogue_answer_is_kept_five_minutes_under_one_key_for_every_way_of_typing_the_search()
    {
        var now = new DateTimeOffset(2026, 12, 23, 12, 0, 0, TimeSpan.Zero);
        var cache = new AmazonCatalogCache { Clock = () => now };
        var answer = new AmazonCatalogAnswer(AmazonCatalogStatus.Ok, "1 product", [new("B0863TXGM3", "Sony WH-1000XM4", "Sony", "", "HEADPHONES")], "query");

        var key = AmazonCatalogCache.Key("ATVPDKIKX0DER", "Sony  WH-1000XM4", null);
        Assert.Equal(key, AmazonCatalogCache.Key(" ATVPDKIKX0DER ", " sony wh-1000xm4 ", ""));
        Assert.Equal(AmazonCatalogCache.Key("ATVPDKIKX0DER", null, "0 27242-91921 7"), AmazonCatalogCache.Key("ATVPDKIKX0DER", "", "027242919217"));
        Assert.NotEqual(key, AmazonCatalogCache.Key("ATVPDKIKX0DER", "sony wh-1000xm5", null));
        Assert.NotEqual(key, AmazonCatalogCache.Key("A2EUQ1WTGCTBG2", "sony wh-1000xm4", null));
        Assert.NotEqual(key, AmazonCatalogCache.Key("ATVPDKIKX0DER", "sony wh-1000xm4", "027242919217"));

        Assert.Null(cache.Get(key));
        cache.Put(key, answer);
        Assert.Same(answer, cache.Get(key));

        now = now.Add(AmazonCatalogCache.Lifetime).AddSeconds(-1);
        Assert.Same(answer, cache.Get(key));
        now = now.AddSeconds(1);
        Assert.Null(cache.Get(key));
        Assert.Equal(TimeSpan.FromMinutes(5), AmazonCatalogCache.Lifetime);

        // Bounded: the oldest answer goes when the table is full.
        for (var i = 0; i <= AmazonCatalogCache.MaxEntries; i++)
        {
            now = now.AddMilliseconds(1);
            cache.Put("k" + i, answer);
        }
        Assert.Null(cache.Get("k0"));
        Assert.Same(answer, cache.Get("k" + AmazonCatalogCache.MaxEntries));
    }

    [Theory]
    [InlineData("GET",  "/api/amazon/fees?asin=B08N5WRWNW&price=24.99",                "status",  "detail")]
    [InlineData("GET",  "/api/amazon/restrictions?asin=B08N5WRWNW&condition=new_new",  "status",  "detail")]
    [InlineData("POST", "/api/amazon/product-form",                                     "status",  "message")]
    [InlineData("GET",  "/api/amazon/product-form/types?query=headphones",              "status",  "message")]
    public async Task The_sixth_request_in_a_burst_is_answered_in_the_routes_own_shape_without_asking_Amazon(
        string method, string path, string statusField, string sentenceField)
    {
        await using var server = await AuditServer.StartAsync(consented: false);
        var now = new DateTimeOffset(2026, 12, 23, 12, 0, 0, TimeSpan.Zero);
        server.Throttle.Clock = () => now;
        using var owner = await server.SignInAsync(OwnerEmail);

        async Task<JsonElement> AskAsync()
        {
            using var request = new HttpRequestMessage(new HttpMethod(method), path);
            if (method == "POST") request.Content = JsonContent.Create(new { draft = new { title = "Sony WH-1000XM4", productType = "HEADPHONES" }, sku = Sku, quantity = 1 });
            var response = await owner.SendAsync(request);
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            return await response.Content.ReadFromJsonAsync<JsonElement>();
        }

        JsonElement normal = default;
        for (var i = 0; i < AmazonReadThrottle.Burst; i++)
        {
            normal = await AskAsync();
            Assert.NotEqual(AmazonReadThrottle.Sentence, normal.GetProperty(sentenceField).GetString());
        }
        var asked = server.World.Requests.Count;
        Assert.True(asked >= AmazonReadThrottle.Burst, "each request of the burst asked the stub");

        var refused = await AskAsync();
        Assert.Equal(AmazonReadThrottle.Sentence, refused.GetProperty(sentenceField).GetString());
        Assert.Contains(refused.GetProperty(statusField).GetString(), new[] { "unavailable", "error" });
        Assert.Equal(asked, server.World.Requests.Count);

        // The same fields the route always answers with, so the phone app reads it like any other answer.
        Assert.Equal(normal.EnumerateObject().Select(p => p.Name), refused.EnumerateObject().Select(p => p.Name));

        // One second later one more goes through.
        now = now.AddSeconds(1);
        Assert.NotEqual(AmazonReadThrottle.Sentence, (await AskAsync()).GetProperty(sentenceField).GetString());
        Assert.True(server.World.Requests.Count > asked);
        Assert.Equal(AmazonReadThrottle.Sentence, (await AskAsync()).GetProperty(sentenceField).GetString());
    }

    [Fact]
    public async Task A_refused_caller_uses_none_of_anybodys_allowance()
    {
        await using var server = await AuditServer.StartAsync(consented: false, answers: ["""{"restrictions":[]}"""]);
        using var stranger = await server.SignInAsync(OtherEmail);
        using var owner = await server.SignInAsync(OwnerEmail);

        // The gate answers first, every time: a stranger is never told about the allowance.
        for (var i = 0; i < 12; i++)
        {
            var refused = await stranger.GetStringAsync("/api/amazon/fees?asin=B08N5WRWNW&price=24.99");
            Assert.Contains(Refusal, refused, StringComparison.Ordinal);
            Assert.DoesNotContain(AmazonReadThrottle.Sentence, refused, StringComparison.Ordinal);
        }
        Assert.Empty(server.World.Requests);

        var answer = await owner.GetFromJsonAsync<JsonElement>("/api/amazon/restrictions?asin=B08N5WRWNW&condition=new_new");
        Assert.Equal("ok", answer.GetProperty("status").GetString());
    }

    [Fact]
    public async Task A_catalogue_search_already_answered_is_not_asked_again_by_anybody_for_five_minutes()
    {
        const string found = """{"items":[{"asin":"B0863TXGM3","summaries":[{"marketplaceId":"ATVPDKIKX0DER","itemName":"Sony WH-1000XM4","brand":"Sony"}]}]}""";
        await using var server = await AuditServer.StartAsync(consented: false, answers: [found, found]);
        var now = new DateTimeOffset(2026, 12, 23, 12, 0, 0, TimeSpan.Zero);
        server.Throttle.Clock = () => now;
        server.Catalog.Clock = () => now;
        using var owner = await server.SignInAsync(OwnerEmail);
        using var stranger = await server.SignInAsync(OtherEmail);

        var first = await owner.GetFromJsonAsync<JsonElement>("/api/amazon/catalog?query=Sony+WH-1000XM4");
        Assert.Equal("B0863TXGM3", first.GetProperty("matches")[0].GetProperty("asin").GetString());
        Assert.Single(server.World.Requests);

        // The same words, typed differently, by somebody else, many times: one request to Amazon in all.
        for (var i = 0; i < 20; i++)
        {
            var again = await stranger.GetFromJsonAsync<JsonElement>("/api/amazon/catalog?query=%20sony%20%20wh-1000xm4");
            Assert.Equal(first.GetRawText(), again.GetRawText());
        }
        Assert.Single(server.World.Requests);

        now = now.Add(AmazonCatalogCache.Lifetime);
        await stranger.GetFromJsonAsync<JsonElement>("/api/amazon/catalog?query=sony+wh-1000xm4");
        Assert.Equal(2, server.World.Requests.Count);
        Assert.All(server.World.Requests, r => Assert.Equal(HttpMethod.Get, r.Method));
    }

    [Fact]
    public async Task The_sixth_different_catalogue_search_in_a_burst_is_unavailable_and_is_not_kept()
    {
        await using var server = await AuditServer.StartAsync(consented: false);
        var now = new DateTimeOffset(2026, 12, 23, 12, 0, 0, TimeSpan.Zero);
        server.Throttle.Clock = () => now;
        server.Catalog.Clock = () => now;
        using var stranger = await server.SignInAsync(OtherEmail);
        using var owner = await server.SignInAsync(OwnerEmail);

        JsonElement normal = default;
        for (var i = 0; i < AmazonReadThrottle.Burst; i++)
            normal = await stranger.GetFromJsonAsync<JsonElement>($"/api/amazon/catalog?query=widget+{i}");
        Assert.Equal("none", normal.GetProperty("status").GetString());
        Assert.Equal(AmazonReadThrottle.Burst, server.World.Requests.Count);

        var refused = await stranger.GetFromJsonAsync<JsonElement>("/api/amazon/catalog?query=widget+5");
        Assert.Equal("unavailable", refused.GetProperty("status").GetString());
        Assert.Equal(AmazonReadThrottle.Sentence, refused.GetProperty("detail").GetString());
        Assert.Equal(0, refused.GetProperty("matches").GetArrayLength());
        Assert.Equal(normal.EnumerateObject().Select(p => p.Name), refused.EnumerateObject().Select(p => p.Name));
        Assert.Equal(AmazonReadThrottle.Burst, server.World.Requests.Count);

        // Another user is not held back by it, and the refusal was not cached for them.
        var other = await owner.GetFromJsonAsync<JsonElement>("/api/amazon/catalog?query=widget+5");
        Assert.Equal("none", other.GetProperty("status").GetString());
        Assert.Equal(AmazonReadThrottle.Burst + 1, server.World.Requests.Count);

        // An answer already held still costs the first user nothing.
        var held = await stranger.GetFromJsonAsync<JsonElement>("/api/amazon/catalog?query=widget+0");
        Assert.Equal("none", held.GetProperty("status").GetString());
        Assert.Equal(AmazonReadThrottle.Burst + 1, server.World.Requests.Count);
    }

    // ── 5. The Amazon page ───────────────────────────────────────────────────────────────────

    private static readonly string[] CredentialBoxes =
        ["AmazonClientId", "AmazonClientSecret", "AmazonRefreshToken", "AmazonMarketplaceId", "AmazonSellerId"];

    [Fact]
    public async Task On_the_hosted_build_the_Amazon_page_has_no_credential_boxes()
    {
        await using var server = await AuditServer.StartAsync(consented: false);
        using var owner = await server.SignInAsync(OwnerEmail);

        var page = await owner.GetStringAsync("/amazon");

        Assert.Contains("The Amazon connection is set on the server.", page, StringComparison.Ordinal);
        foreach (var id in CredentialBoxes.Append("AmazonSandbox"))
            Assert.DoesNotContain($"id=\"{id}\"", page, StringComparison.Ordinal);
        Assert.DoesNotContain("Where these come from", page, StringComparison.Ordinal);
        Assert.DoesNotContain("restart the app", page, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("amzn1.", page, StringComparison.Ordinal);
        Assert.DoesNotContain("A1SELLERTOKEN", page, StringComparison.Ordinal);

        // What still works there: the state, the agreement and the connection check.
        Assert.Contains("Connect Amazon", page, StringComparison.Ordinal);
        Assert.Contains("Running now:", page, StringComparison.Ordinal);
        Assert.Contains("id=\"AmazonProductionConsent\"", page, StringComparison.Ordinal);
        Assert.Contains("id=\"check\"", page, StringComparison.Ordinal);
    }

    [Fact]
    public async Task On_the_desktop_build_the_Amazon_page_still_has_its_five_boxes()
    {
        var root = Path.Combine(Path.GetTempPath(), "ing-amazon-audit-desktop", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var builder = WebApplication.CreateBuilder(new WebApplicationOptions { ContentRootPath = root, EnvironmentName = "Production" });
            builder.Logging.ClearProviders();
            builder.WebHost.UseUrls("http://127.0.0.1:0");
            builder.Services.AddSingleton(new CredentialsStore(Path.Combine(root, "credentials.json")));
            AmazonAccess.AddAmazon(builder, hosted: false);

            await using var app = builder.Build();
            AmazonConnectPage.Map(app);
            await app.StartAsync();

            using var client = new HttpClient { BaseAddress = new Uri(app.Urls.First()) };
            var page = await client.GetStringAsync("/amazon");

            foreach (var id in CredentialBoxes.Append("AmazonSandbox").Append("AmazonProductionConsent"))
                Assert.Contains($"id=\"{id}\"", page, StringComparison.Ordinal);
            Assert.Contains("Where these come from", page, StringComparison.Ordinal);
            Assert.Contains("Restart the app, then use Check connection", page, StringComparison.Ordinal);
            Assert.DoesNotContain("set on the server", page, StringComparison.Ordinal);

            await app.StopAsync();
        }
        finally
        {
            try { Directory.Delete(root, recursive: true); } catch { /* a temp folder, not the point */ }
        }
    }

    // ── 6. Wording ───────────────────────────────────────────────────────────────────────────

    /// <summary>
    /// The words published, live, listed and success belong to a listing Amazon reports as buyable.
    /// No sentence written in the Amazon services uses them, apart from the lines named here.
    /// </summary>
    [Fact]
    public void No_sentence_in_the_Amazon_services_says_published_live_listed_or_success()
    {
        // Each of these is not a claim about a listing, and says why.
        string[] allowed =
        [
            "ForbiddenWords = [",                    // the list of phrases other tests check sentences against
            "status.Equals(\"Success\"",             // Amazon's own Status word on a fee estimate, compared, never shown
            "This is not a published listing.",      // the text report saying a submission is NOT one (pinned by AmazonSubmissionTests)
        ];

        var word = new Regex(@"\b(published|live|listed|success\w*)\b", RegexOptions.IgnoreCase);
        var quoted = new Regex("\"(?:[^\"\\\\]|\\\\.)*\"");
        var hole = new Regex(@"\{+[^{}]*\}+");
        var found = new List<string>();

        foreach (var file in Directory.GetFiles(Path.Combine(RepoRoot(), "ING eBay AutoLister", "Services"), "Amazon*.cs"))
        {
            var raw = false;
            foreach (var line in File.ReadAllLines(file))
            {
                var trimmed = line.TrimStart();
                var fences = Regex.Matches(line, "\"\"\"").Count;

                // Inside a raw string every line is text; outside one, only what is between quotes.
                string text;
                if (raw && fences == 0) text = hole.Replace(line, " ");
                else if (trimmed.StartsWith("//", StringComparison.Ordinal)) text = "";
                else text = string.Join(" ", quoted.Matches(hole.Replace(line, " ")).Select(m => m.Value));

                if (fences % 2 == 1) raw = !raw;

                if (word.IsMatch(text) && !allowed.Any(a => line.Contains(a, StringComparison.Ordinal)))
                    found.Add($"{Path.GetFileName(file)}: {trimmed}");
            }
        }

        Assert.Empty(found);
    }

    // ── Plumbing ─────────────────────────────────────────────────────────────────────────────

    /// <summary>One request to a route, with every field any of the routes reads, so no route is refused for a missing one.</summary>
    private static HttpRequestMessage Request(string method, string pattern)
    {
        var path = pattern.Replace("{productType}", "HEADPHONES", StringComparison.Ordinal).Replace("{name?}", "", StringComparison.Ordinal) +
                   $"?sku={Sku}&asin=B08N5WRWNW&price=499.00&condition=new_new&query=headphones&title=Sony+WH-1000XM4";

        var request = new HttpRequestMessage(new HttpMethod(method), path);
        if (method is "POST" or "PATCH")
            request.Content = JsonContent.Create(new
            {
                // A stranger withdrawing the agreement, turning the switch on, re-pointing the link, changing the listing.
                agree = false, enabled = true,
                sku = Sku, asin = "B08N5WRWNW", condition = "new_new", price = 499.00, quantity = 1,
                title = "Sony WH-1000XM4", productType = "HEADPHONES", query = "headphones",
                ebayItemId = "256999999999", draftKey = "work-other",
                imageBase64 = Convert.ToBase64String(Jpeg()),
                draft = new { title = "Sony WH-1000XM4", productType = "HEADPHONES", price = 499.00 },
            });
        return request;
    }

    /// <summary>The smallest JPEG header the photo route accepts.</summary>
    private static byte[] Jpeg()
    {
        var bytes = new List<byte> { 0xff, 0xd8 };
        bytes.AddRange([0xff, 0xe0, 0x00, 0x10, 0x4a, 0x46, 0x49, 0x46, 0x00, 1, 1, 0, 0, 1, 0, 1, 0, 0]);
        bytes.AddRange([0xff, 0xc0, 0x00, 0x11, 0x08, 0x04, 0xb0, 0x06, 0x40, 3, 1, 0x22, 0, 2, 0x11, 1, 3, 0x11, 1]);
        bytes.AddRange([0xff, 0xda, 0x00, 0x02, 1, 2, 3, 0xff, 0xd9]);
        return [.. bytes];
    }

    private static string Handler(string program, string mappedAs)
    {
        var start = program.IndexOf(mappedAs, StringComparison.Ordinal);
        Assert.True(start >= 0, $"Program.cs no longer maps {mappedAs}.");
        var next = program.IndexOf("\napp.Map", start + mappedAs.Length, StringComparison.Ordinal);
        return next < 0 ? program[start..] : program[start..next];
    }

    private static string ReadSource(string name) => File.ReadAllText(Path.Combine(RepoRoot(), "ING eBay AutoLister", name));

    private static string RepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "ING eBay AutoLister.slnx")))
            dir = dir.Parent;
        Assert.True(dir is not null, "could not find the repository root above " + AppContext.BaseDirectory);
        return dir!.FullName;
    }

    private sealed record Sent(HttpMethod Method, string Url, string Body);

    /// <summary>Amazon, Login with Amazon and every other site, as one stub. Nothing leaves the process.</summary>
    private sealed class StubWorld(IEnumerable<string> answers) : HttpMessageHandler
    {
        private readonly Queue<string> _answers = new(answers);

        /// <summary>Everything asked of Amazon's API or of any other site.</summary>
        public List<Sent> Requests { get; } = [];

        /// <summary>How many times Login with Amazon was asked for a token.</summary>
        public int TokenRequests { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var url = request.RequestUri!.AbsoluteUri;
            if (url.StartsWith(AmazonEndpoints.LwaTokenUrl, StringComparison.Ordinal))
            {
                TokenRequests++;
                return Json("""{"access_token":"Atza|StubAccessToken","token_type":"bearer","expires_in":3600}""");
            }

            var body = request.Content is null ? "" : await request.Content.ReadAsStringAsync(cancellationToken);
            lock (Requests) Requests.Add(new Sent(request.Method, url, body));
            return Json(_answers.Count > 0 ? _answers.Dequeue() : "{}");
        }

        private static HttpResponseMessage Json(string body) =>
            new(HttpStatusCode.OK) { Content = new StringContent(body, Encoding.UTF8, "application/json") };
    }

    private sealed class StubFactory(StubWorld handler) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(handler, disposeHandler: false);
    }

    private sealed class RecordingEbay : IStockSyncEbay
    {
        public List<string> Calls { get; } = [];

        public Task<IReadOnlyDictionary<string, EbayStock>> ActiveAsync(CancellationToken ct)
        {
            Calls.Add("read");
            return Task.FromResult<IReadOnlyDictionary<string, EbayStock>>(new Dictionary<string, EbayStock>());
        }

        public Task SetQuantityAsync(EbayStock listing, int quantity) { Calls.Add($"set {listing.ItemId} {quantity}"); return Task.CompletedTask; }

        public Task EndAsync(string itemId) { Calls.Add($"end {itemId}"); return Task.CompletedTask; }
    }

    /// <summary>
    /// The hosted wiring: real sign-in, two real accounts, every Amazon mapper Program.cs calls, a
    /// production (not sandbox) connection, and a stub in place of Amazon.
    /// </summary>
    private sealed class AuditServer(WebApplication app, string root, StubWorld world) : IAsyncDisposable
    {
        /// <summary>Test-only: puts an eBay sale of the linked item on the caller's record, as an import would.</summary>
        public const string SoldOnEbayPath = "/test/sold-on-ebay";

        /// <summary>Test-only: the line <c>/api/earnings/import</c> runs after a good import.</summary>
        public const string ImportPath = "/test/after-ebay-import";

        private readonly List<HttpClient> _clients = [];

        public StubWorld World => world;
        public IAmazonConsent Consent => app.Services.GetRequiredService<IAmazonConsent>();
        public AmazonListingStore Listings => app.Services.GetRequiredService<AmazonListingStore>();
        public AmazonSalesStore Sales => app.Services.GetRequiredService<AmazonSalesStore>();
        public AmazonPhotoLinks Photos => app.Services.GetRequiredService<AmazonPhotoLinks>();
        public AmazonReadThrottle Throttle => app.Services.GetRequiredService<AmazonReadThrottle>();
        public AmazonCatalogCache Catalog => app.Services.GetRequiredService<AmazonCatalogCache>();
        public RecordingEbay Ebay => (RecordingEbay)app.Services.GetRequiredService<IStockSyncEbay>();
        public long StrangerId => app.Services.GetRequiredService<UserStore>().FindByEmail(OtherEmail)!.Id;

        /// <summary>Every mapped route under /api/amazon, at /amazon, or under /amazon-photo, one entry per HTTP method.</summary>
        public List<(string Route, RouteEndpoint Endpoint)> AmazonEndpoints() =>
            ((IEndpointRouteBuilder)app).DataSources
                .SelectMany(source => source.Endpoints)
                .OfType<RouteEndpoint>()
                .Where(e => e.RoutePattern.RawText is { } pattern &&
                            (pattern.StartsWith("/api/amazon", StringComparison.OrdinalIgnoreCase) ||
                             pattern.Equals("/amazon", StringComparison.OrdinalIgnoreCase) ||
                             pattern.StartsWith("/amazon-photo", StringComparison.OrdinalIgnoreCase)))
                .SelectMany(e => (e.Metadata.GetMetadata<IHttpMethodMetadata>()?.HttpMethods ?? ["ANY"])
                    .Select(method => ($"{method} {e.RoutePattern.RawText}", e)))
                .ToList();

        /// <summary>The owner's listing, as a submission would have recorded it, linked to an eBay item.</summary>
        public void SeedOwnerListing()
        {
            Listings.NoteSubmission(1, Sku, "B08N5WRWNW", "Apple MacBook Air", 549.99m, "USD", 3, "new_new", "", "offer", "7b1e4f92");
            Sales.NoteLink(1, Sku, EbayItem, "work-abc");
        }

        /// <summary>Everything a stranger could have changed, as one comparable line.</summary>
        public string Snapshot()
        {
            var stranger = StrangerId;
            var row = Listings.Find(1, Sku);
            var photos = Directory.Exists(Photos.Folder) ? Directory.EnumerateFiles(Photos.Folder).Count() : 0;

            return string.Join(" | ",
                $"agreed={Consent.At.Length > 0}",
                $"switch={Sales.SyncEnabled(1)}/{Sales.SyncEnabled(stranger)}",
                $"links={string.Join(",", Sales.Links(1).Select(l => $"{l.Sku}>{l.EbayItemId}>{l.DraftKey}"))}/{Sales.Links(stranger).Count}",
                $"events={Sales.Events(1).Count}/{Sales.Events(stranger).Count}",
                $"row={row?.Price}>{row?.Quantity}>{row?.PendingKind}>{row?.PendingValue}>{row?.AmazonState}",
                $"rows={Listings.List(1).Count}/{Listings.List(stranger).Count}",
                $"photos={photos}");
        }

        public static async Task<AuditServer> StartAsync(bool consented = false, params string[] answers)
        {
            var root = Path.Combine(Path.GetTempPath(), "ing-amazon-audit", Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(root);

            var settings = new Dictionary<string, string?>
            {
                [CredentialCipher.KeySetting]                  = "a-test-only-encryption-key-of-sufficient-length",
                ["Credentials:AmazonClientId"]                 = "amzn1.application-oa2-client.stub",
                ["Credentials:AmazonClientSecret"]             = "amzn1.oa2-cs.v1.NotARealSecret",
                ["Credentials:AmazonRefreshToken"]             = "Atzr|NotARealRefreshToken",
                ["Credentials:AmazonMarketplaceId"]            = "ATVPDKIKX0DER",
                ["Credentials:AmazonSellerId"]                 = "A1SELLERTOKEN",
                ["Credentials:AmazonSandbox"]                  = "false",     // production settings
                [AmazonAccessOptions.OwnerSetting]             = "1",
                [AmazonPhotoLinkEndpoints.PublicBaseSetting]   = "https://engine.example.test",
            };

            var builder = WebApplication.CreateBuilder(new WebApplicationOptions { ContentRootPath = root, EnvironmentName = "Production" });
            builder.Logging.ClearProviders();
            builder.WebHost.UseUrls("http://127.0.0.1:0");
            builder.Configuration.AddInMemoryCollection(settings);

            PerUserData.AddUserScope(builder, hosted: true);
            HostedAuth.AddAccounts(builder, hosted: true, secureCookie: false);
            builder.Services.AddSingleton<ListingDatabase>();
            builder.Services.AddSingleton<ActionLog>();
            PerUserCredentials.AddCredentials(builder, "unused.json", hosted: true);

            // The Amazon registrations Program.cs makes, with the stub where the network would be.
            var world = new StubWorld(answers);
            builder.Services.AddSingleton<IHttpClientFactory>(new StubFactory(world));
            AmazonAccess.AddAmazon(builder, hosted: true);
            builder.Services.AddSingleton<AmazonService>();
            builder.Services.AddSingleton<AmazonCatalogService>();
            builder.Services.AddSingleton<AmazonSellabilityService>();
            AmazonReadLimits.AddServices(builder.Services);
            builder.Services.AddSingleton(new AmazonSchemaCache(Path.Combine(root, "schemas")));
            builder.Services.AddSingleton<AmazonProductTypeService>();
            builder.Services.AddSingleton<AmazonListingSubmitService>();
            builder.Services.AddSingleton(new AmazonPhotoLinks(root));
            builder.Services.AddSingleton<AmazonListingStore>();
            builder.Services.AddSingleton<AmazonListingsService>();
            builder.Services.AddSingleton<EarningsStore>();
            builder.Services.AddSingleton<WorkRecoveryStore>();
            builder.Services.AddSingleton<AmazonSalesStore>();
            builder.Services.AddSingleton<AmazonSalesService>();
            builder.Services.AddSingleton<IStockSyncEbay>(new RecordingEbay());
            builder.Services.AddSingleton<StockSyncService>();

            var app = builder.Build();
            app.Services.GetRequiredService<AmazonSalesService>().Wait = (_, _) => Task.CompletedTask;
            HostedAuth.UseSignedInUser(app, hosted: true);
            HostedAuth.RequireSignIn(app, hosted: true);
            HostedAuth.MapAccountEndpoints(app, hosted: true);

            foreach (var (_, map) in Mappers) map(app);

            // An eBay sale of the linked item on the caller's own record, dated after the link was made.
            app.MapPost(SoldOnEbayPath, (EarningsStore earnings) =>
            {
                earnings.Upsert(new FlipRecord
                {
                    Source = "ebay", OrderId = "11-11111-11111", LineItemId = "line-1", ListingId = EbayItem, Title = "Apple MacBook Air",
                    SoldUtc = DateTimeOffset.UtcNow.AddMinutes(5), Quantity = 1, SalePrice = 549.99m, Status = "paid",
                });
                return Results.Ok(new { });
            });

            // What /api/earnings/import does after a good import: the same one line.
            app.MapPost(ImportPath, async (HttpContext http, CancellationToken ct) =>
            {
                await AmazonStockSyncEndpoints.AfterEbayImportAsync(http, ct);
                return Results.Ok(new { });
            });

            await app.StartAsync();

            var users = app.Services.GetRequiredService<UserStore>();
            Assert.True(users.Create(OwnerEmail, Password, "Owner").Succeeded);
            Assert.True(users.Create(OtherEmail, Password, "Stranger").Succeeded);
            Assert.Equal(1, users.FindByEmail(OwnerEmail)!.Id);
            Assert.NotEqual(1, users.FindByEmail(OtherEmail)!.Id);

            var server = new AuditServer(app, root, world);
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
