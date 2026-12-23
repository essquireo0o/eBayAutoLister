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
    [InlineData("GET",    "/api/amazon/listings")]
    [InlineData("PATCH",  "/api/amazon/listings/price")]
    [InlineData("PATCH",  "/api/amazon/listings/quantity")]
    [InlineData("DELETE", "/api/amazon/listings?sku=ING-TEST-001")]
    [InlineData("POST",   "/api/amazon/listings/forget")]
    [InlineData("GET",    "/api/amazon/sales")]
    [InlineData("POST",   "/api/amazon/sales/refresh")]
    [InlineData("GET",    "/api/amazon/stock-sync")]
    [InlineData("POST",   "/api/amazon/stock-sync")]
    [InlineData("GET",    "/api/amazon/links")]
    [InlineData("POST",   "/api/amazon/links")]
    public async Task Every_seller_private_route_refuses_a_non_owner(string method, string path)
    {
        await using var server = await GateServer.StartAsync(owner: true, consented: true);
        using var stranger = await server.SignInAsync(OtherEmail);

        using var request = new HttpRequestMessage(new HttpMethod(method), path);
        if (method is "POST" or "PATCH")
            request.Content = JsonContent.Create(path.EndsWith("/consent", StringComparison.Ordinal)
                ? new { agree = false }
                : (object)new { sku = "ING-TEST-001", asin = "B08N5WRWNW", title = "Sony WH-1000XM4", productType = "HEADPHONES", price = 9.99, quantity = 1 });

        var response = await stranger.SendAsync(request);
        var body = await response.Content.ReadAsStringAsync();

        Assert.Contains("not available on this account", body, StringComparison.Ordinal);
        Assert.Empty(server.Amazon.Requests);

        // The stranger could not withdraw the owner's agreement either.
        Assert.NotEqual("", server.Consent.At);
    }

    [Theory]
    [InlineData("GET",    "/api/amazon/listings")]
    [InlineData("PATCH",  "/api/amazon/listings/price")]
    [InlineData("PATCH",  "/api/amazon/listings/quantity")]
    [InlineData("DELETE", "/api/amazon/listings?sku=ING-TEST-001")]
    [InlineData("POST",   "/api/amazon/listings/forget")]
    public async Task The_listings_routes_answer_nobody_who_is_signed_out_and_tell_a_non_owner_nothing(string method, string path)
    {
        // The owner has a listing on record. Neither a stranger nor a signed-out caller may see or change it.
        await using var server = await GateServer.StartAsync(owner: true, consented: true, Accepted);
        using var owner = await server.SignInAsync(OwnerEmail);
        await owner.PostAsJsonAsync(AmazonSubmitEndpoints.OfferPath, Offer());
        Assert.Single(server.Amazon.Requests);

        using var stranger = await server.SignInAsync(OtherEmail);
        using var request = new HttpRequestMessage(new HttpMethod(method), path);
        if (method is "POST" or "PATCH") request.Content = JsonContent.Create(new { sku = "ING-TEST-001", price = 1.00, quantity = 0 });
        var answer = await (await stranger.SendAsync(request)).Content.ReadFromJsonAsync<JsonElement>();

        Assert.Equal("not_your_amazon_account", answer.GetProperty("state").GetString());
        Assert.Equal("not_owner", answer.GetProperty("code").GetString());
        Assert.False(answer.TryGetProperty("listings", out _));

        using var anonymous = server.NewClient();
        using var unsigned = new HttpRequestMessage(new HttpMethod(method), path);
        if (method is "POST" or "PATCH") unsigned.Content = JsonContent.Create(new { sku = "ING-TEST-001", price = 1.00, quantity = 0 });
        var refused = await anonymous.SendAsync(unsigned);
        Assert.True(refused.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden, $"signed out got {(int)refused.StatusCode}");

        // Still only the owner's own submission: nothing either caller sent reached Amazon.
        Assert.Single(server.Amazon.Requests);
        Assert.Equal("", server.Listings.Find(1, "ING-TEST-001")!.PendingKind);
    }

    [Fact]
    public async Task The_owners_submission_is_recorded_listed_and_changed_only_against_the_stub()
    {
        const string search = """{"numberOfResults":1,"items":[{"sku":"ING-TEST-001","summaries":[{"marketplaceId":"ATVPDKIKX0DER","asin":"B08N5WRWNW","productType":"LAPTOP","status":["BUYABLE","DISCOVERABLE"],"itemName":"Apple MacBook Air"}],"issues":[],"offers":[{"marketplaceId":"ATVPDKIKX0DER","offerType":"B2C","price":{"currencyCode":"USD","amount":"549.99"}}],"fulfillmentAvailability":[{"fulfillmentChannelCode":"DEFAULT","quantity":3}]}]}""";
        await using var server = await GateServer.StartAsync(owner: true, consented: true, Accepted, search, Accepted, Accepted, Accepted);
        using var owner = await server.SignInAsync(OwnerEmail);

        var before = await owner.GetFromJsonAsync<JsonElement>("/api/amazon/listings");
        Assert.Equal(0, before.GetProperty("count").GetInt32());
        Assert.Empty(server.Amazon.Requests);

        await owner.PostAsJsonAsync(AmazonSubmitEndpoints.OfferPath, new
        {
            asin = "B08N5WRWNW", sku = "ING-TEST-001", condition = "new_new", price = 549.99, quantity = 3, title = "MacBook Air as chosen",
        });
        var recorded = server.Listings.Find(1, "ING-TEST-001")!;
        Assert.Equal("MacBook Air as chosen", recorded.Title);
        Assert.Equal("7b1e4f92", recorded.SubmissionId);
        // The title is for the record only: it is not in what went to Amazon.
        Assert.Equal(HttpMethod.Put, server.Amazon.Requests[0].Method);

        var listed = await owner.GetFromJsonAsync<JsonElement>("/api/amazon/listings");
        Assert.Equal("ok", listed.GetProperty("status").GetString());
        var row = listed.GetProperty("listings")[0];
        Assert.Equal("Apple MacBook Air", row.GetProperty("title").GetString());
        Assert.Equal(549.99m, row.GetProperty("price").GetDecimal());
        Assert.Equal(3, row.GetProperty("quantity").GetInt32());
        Assert.Equal("BUYABLE", row.GetProperty("amazonStatuses")[0].GetString());
        Assert.Equal("https://www.amazon.com/dp/B08N5WRWNW", row.GetProperty("url").GetString());

        using var price = new HttpRequestMessage(HttpMethod.Patch, "/api/amazon/listings/price") { Content = JsonContent.Create(new { sku = "ING-TEST-001", price = 499.00 }) };
        var priced = await (await owner.SendAsync(price)).Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal("submitted", priced.GetProperty("state").GetString());
        Assert.True(priced.GetProperty("awaitingAmazon").GetBoolean());

        using var quantity = new HttpRequestMessage(HttpMethod.Patch, "/api/amazon/listings/quantity") { Content = JsonContent.Create(new { sku = "ING-TEST-001", quantity = 1 }) };
        Assert.Equal("submitted", (await (await owner.SendAsync(quantity)).Content.ReadFromJsonAsync<JsonElement>()).GetProperty("state").GetString());

        var removed = await (await owner.DeleteAsync("/api/amazon/listings?sku=ING-TEST-001")).Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal("submitted", removed.GetProperty("state").GetString());
        Assert.Equal("Removal submitted, awaiting Amazon.", removed.GetProperty("headline").GetString());

        Assert.Equal([HttpMethod.Put, HttpMethod.Get, HttpMethod.Patch, HttpMethod.Patch, HttpMethod.Delete],
            server.Amazon.Requests.Select(r => r.Method));
        Assert.Equal("remove", server.Listings.Find(1, "ING-TEST-001")!.PendingKind);
    }

    // ── Amazon sales, the eBay link and the stock sync ───────────────────────────────────────

    [Theory]
    [InlineData("GET",  "/api/amazon/sales")]
    [InlineData("POST", "/api/amazon/sales/refresh")]
    [InlineData("GET",  "/api/amazon/stock-sync")]
    [InlineData("POST", "/api/amazon/stock-sync")]
    [InlineData("GET",  "/api/amazon/links")]
    [InlineData("POST", "/api/amazon/links")]
    public async Task The_sales_and_stock_sync_routes_tell_a_stranger_nothing_and_let_them_change_nothing(string method, string path)
    {
        // The owner has a linked listing on record. A stranger may not see it, link to it or move the switch.
        await using var server = await GateServer.StartAsync(owner: true, consented: true, Accepted);
        using var owner = await server.SignInAsync(OwnerEmail);
        await owner.PostAsJsonAsync(AmazonSubmitEndpoints.OfferPath, new
        {
            asin = "B08N5WRWNW", sku = "ING-TEST-001", condition = "new_new", price = 549.99, quantity = 3, ebayItemId = "256123456789",
        });
        Assert.Equal("256123456789", Assert.Single(server.Sales.Links(1)).EbayItemId);

        object body = new { enabled = true, sku = "ING-TEST-001", ebayItemId = "256999999999", draftKey = "work-abc" };
        using var stranger = await server.SignInAsync(OtherEmail);
        using var request = new HttpRequestMessage(new HttpMethod(method), path);
        if (method == "POST") request.Content = JsonContent.Create(body);
        var answer = await (await stranger.SendAsync(request)).Content.ReadFromJsonAsync<JsonElement>();

        Assert.Equal("not_your_amazon_account", answer.GetProperty("state").GetString());
        Assert.Equal("not_owner", answer.GetProperty("code").GetString());
        foreach (var name in new[] { "sales", "links", "enabled", "sync" }) Assert.False(answer.TryGetProperty(name, out _), name);

        using var anonymous = server.NewClient();
        using var unsigned = new HttpRequestMessage(new HttpMethod(method), path);
        if (method == "POST") unsigned.Content = JsonContent.Create(body);
        var refused = await anonymous.SendAsync(unsigned);
        Assert.True(refused.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden, $"signed out got {(int)refused.StatusCode}");

        // Nothing moved: the switch is still off, the link is the owner's own, and only the owner's submission reached Amazon.
        Assert.False(server.Sales.SyncEnabled(1));
        Assert.Equal("256123456789", Assert.Single(server.Sales.Links(1)).EbayItemId);
        Assert.Single(server.Amazon.Requests);
        Assert.Empty(server.Ebay.Calls);
    }

    [Fact]
    public async Task The_owners_Amazon_sale_is_read_and_shown_and_with_the_switch_off_nothing_is_changed_anywhere()
    {
        var bought = DateTimeOffset.UtcNow.AddMinutes(5).ToString("yyyy-MM-dd'T'HH:mm:ss'Z'");
        var orders = """{"payload":{"Orders":[{"AmazonOrderId":"902-3159896-1390916","PurchaseDate":"BOUGHT","LastUpdateDate":"BOUGHT","OrderStatus":"Unshipped","BuyerInfo":{"BuyerEmail":"buyer-secret@marketplace.amazon.com","BuyerName":"Pat Buyer"},"ShippingAddress":{"Name":"Pat Buyer","AddressLine1":"1 Secret Street"}}]}}"""
            .Replace("BOUGHT", bought);
        const string items = """{"payload":{"AmazonOrderId":"902-3159896-1390916","OrderItems":[{"ASIN":"B08N5WRWNW","SellerSKU":"ING-TEST-001","OrderItemId":"68828574383266","Title":"Apple MacBook Air","QuantityOrdered":1,"ItemPrice":{"CurrencyCode":"USD","Amount":"549.99"}}]}}""";
        await using var server = await GateServer.StartAsync(owner: true, consented: true, Accepted, orders, items);
        using var owner = await server.SignInAsync(OwnerEmail);

        // The submission names the eBay listing it came from. That is kept here and is not in what went to Amazon.
        await owner.PostAsJsonAsync(AmazonSubmitEndpoints.OfferPath, new
        {
            asin = "B08N5WRWNW", sku = "ING-TEST-001", condition = "new_new", price = 549.99, quantity = 1,
            title = "MacBook Air as chosen", ebayItemId = "256123456789", draftKey = "work-abc",
        });
        var link = Assert.Single(server.Sales.Links(1));
        Assert.Equal(("ING-TEST-001", "256123456789", "work-abc"), (link.Sku, link.EbayItemId, link.DraftKey));

        // Off until the owner says otherwise.
        var state = await owner.GetFromJsonAsync<JsonElement>("/api/amazon/stock-sync");
        Assert.False(state.GetProperty("enabled").GetBoolean());
        Assert.Equal("Keep eBay and Amazon stock in step", state.GetProperty("label").GetString());

        var response = await owner.PostAsync("/api/amazon/sales/refresh", null);
        var text = await response.Content.ReadAsStringAsync();
        var refreshed = JsonDocument.Parse(text).RootElement;

        Assert.Equal("ok", refreshed.GetProperty("read").GetProperty("status").GetString());
        var sale = Assert.Single(refreshed.GetProperty("sales").EnumerateArray());
        Assert.Equal("ING-TEST-001", sale.GetProperty("sku").GetString());
        Assert.Equal("MacBook Air as chosen", sale.GetProperty("title").GetString());
        Assert.Equal(549.99m, sale.GetProperty("itemPrice").GetDecimal());
        Assert.Equal("Unshipped", sale.GetProperty("amazonStatus").GetString());
        Assert.Equal("256123456789", sale.GetProperty("ebayItemId").GetString());
        Assert.Equal("off", sale.GetProperty("stock").GetProperty("outcome").GetString());
        Assert.Equal("Sold on Amazon. Stock sync is off, so your eBay listing was not changed.", sale.GetProperty("stock").GetProperty("line").GetString());
        foreach (var secret in new[] { "Pat Buyer", "Secret Street", "buyer-secret" }) Assert.DoesNotContain(secret, text);

        // One submission (the stub), then two reads. No write of any kind followed the sale.
        Assert.Equal([HttpMethod.Put, HttpMethod.Get, HttpMethod.Get], server.Amazon.Requests.Select(r => r.Method));
        Assert.Empty(server.Ebay.Calls);

        // The stored view asks Amazon nothing.
        var stored = await owner.GetFromJsonAsync<JsonElement>("/api/amazon/sales");
        Assert.Single(stored.GetProperty("sales").EnumerateArray());
        Assert.Equal("https://www.ebay.com/itm/256123456789", stored.GetProperty("links")[0].GetProperty("ebayUrl").GetString());
        Assert.Equal(3, server.Amazon.Requests.Count);
    }

    [Fact]
    public async Task The_switch_moves_only_when_the_owner_says_which_way()
    {
        await using var server = await GateServer.StartAsync(owner: true, consented: true);
        using var owner = await server.SignInAsync(OwnerEmail);

        var unsaid = await (await owner.PostAsJsonAsync("/api/amazon/stock-sync", new { })).Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal("bad_request", unsaid.GetProperty("status").GetString());
        Assert.False(server.Sales.SyncEnabled(1));

        var on = await (await owner.PostAsJsonAsync("/api/amazon/stock-sync", new { enabled = true })).Content.ReadFromJsonAsync<JsonElement>();
        Assert.True(on.GetProperty("enabled").GetBoolean());
        Assert.True(server.Sales.SyncEnabled(1));

        var off = await (await owner.PostAsJsonAsync("/api/amazon/stock-sync", new { enabled = false })).Content.ReadFromJsonAsync<JsonElement>();
        Assert.False(off.GetProperty("enabled").GetBoolean());
        Assert.False(server.Sales.SyncEnabled(1));
        Assert.Empty(server.Amazon.Requests);
        Assert.Empty(server.Ebay.Calls);
    }

    [Fact]
    public async Task A_link_can_only_be_made_for_a_sku_the_owner_submitted_from_this_app()
    {
        await using var server = await GateServer.StartAsync(owner: true, consented: true, Accepted);
        using var owner = await server.SignInAsync(OwnerEmail);
        await owner.PostAsJsonAsync(AmazonSubmitEndpoints.OfferPath, new
        {
            asin = "B08N5WRWNW", sku = "ING-TEST-001", condition = "new_new", price = 549.99, quantity = 1, draftKey = "work-abc",
        });

        var foreign = await (await owner.PostAsJsonAsync("/api/amazon/links", new { sku = "SOMEONE-ELSES", ebayItemId = "256123456789" }))
            .Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal("blocked", foreign.GetProperty("status").GetString());

        // The draft went up on eBay: the app says which item it became.
        var attached = await (await owner.PostAsJsonAsync("/api/amazon/links", new { draftKey = "work-abc", ebayItemId = "256123456789" }))
            .Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal(1, attached.GetProperty("changed").GetInt32());

        var link = Assert.Single(server.Sales.Links(1));
        Assert.Equal(("ING-TEST-001", "256123456789"), (link.Sku, link.EbayItemId));
        Assert.Single(server.Amazon.Requests);   // the submission; linking sent nothing
    }

    [Fact]
    public async Task The_owner_cannot_change_or_remove_a_listing_before_agreeing_to_production()
    {
        await using var server = await GateServer.StartAsync(owner: true, consented: false);
        using var owner = await server.SignInAsync(OwnerEmail);
        server.Listings.NoteSubmission(1, "ING-TEST-001", "B08N5WRWNW", "t", 549.99m, "USD", 3, "new_new", "", "offer", "");

        using var price = new HttpRequestMessage(HttpMethod.Patch, "/api/amazon/listings/price") { Content = JsonContent.Create(new { sku = "ING-TEST-001", price = 499.00 }) };
        var priced = await (await owner.SendAsync(price)).Content.ReadFromJsonAsync<JsonElement>();
        var removed = await (await owner.DeleteAsync("/api/amazon/listings?sku=ING-TEST-001")).Content.ReadFromJsonAsync<JsonElement>();

        Assert.Equal(AmazonSubmissionState.NotConfigured, priced.GetProperty("state").GetString());
        Assert.Equal(AmazonSubmissionState.NotConfigured, removed.GetProperty("state").GetString());
        Assert.Empty(server.Amazon.Requests);
        Assert.Equal("", server.Consent.At);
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

    /// <summary>Stands in for eBay in the stock sync. Records what it was asked; nothing leaves the process.</summary>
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

    private sealed class GateServer(WebApplication app, string root, StubAmazon amazon) : IAsyncDisposable
    {
        private readonly List<HttpClient> _clients = [];

        public StubAmazon Amazon => amazon;
        public IAmazonConsent Consent => app.Services.GetRequiredService<IAmazonConsent>();
        public AmazonOptions Options => app.Services.GetRequiredService<AmazonOptions>();
        public AmazonListingStore Listings => app.Services.GetRequiredService<AmazonListingStore>();
        public AmazonSalesStore Sales => app.Services.GetRequiredService<AmazonSalesStore>();
        public RecordingEbay Ebay => (RecordingEbay)app.Services.GetRequiredService<IStockSyncEbay>();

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

            AmazonConnectPage.Map(app);
            AmazonSubmitEndpoints.Map(app);
            AmazonListingFillEndpoints.Map(app);
            AmazonProductForm.Map(app);
            AmazonAccessEndpoints.Map(app);
            AmazonCatalogEndpoints.Map(app);
            AmazonSellabilityEndpoints.Map(app);
            AmazonListingsEndpoints.Map(app);
            AmazonStockSyncEndpoints.Map(app);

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
