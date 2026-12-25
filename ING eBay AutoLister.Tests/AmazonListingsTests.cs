using System.Net;
using System.Text;
using System.Text.Json;
using ING_eBay_AutoLister.Services;
using Microsoft.Data.Sqlite;

namespace ING_eBay_AutoLister.Tests;

/// <summary>
/// The local record of Amazon submissions, <c>GET /api/amazon/listings</c>, and the price, quantity
/// and remove changes. Amazon is a stub at the HTTP layer throughout: no request here reaches it.
/// The owner gate on the routes is proven in <see cref="AmazonOwnerGateTests"/>.
/// </summary>
public class AmazonListingsTests : IDisposable
{
    private const string Market = "ATVPDKIKX0DER";
    private const long Owner = 1;

    private readonly string _folder = Path.Combine(Path.GetTempPath(), "ing-amazon-listings-tests", Guid.NewGuid().ToString("N"));
    private readonly string _databasePath;

    public AmazonListingsTests()
    {
        Directory.CreateDirectory(_folder);
        _databasePath = Path.Combine(_folder, "ing_listing_engine.db");
    }

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        try { Directory.Delete(_folder, recursive: true); } catch { /* a temp folder */ }
    }

    /// <summary>A search answer in the shape of Amazon's published model (ItemSearchResults), two items.</summary>
    private const string SearchTwo = """
        {
          "numberOfResults": 2,
          "pagination": {},
          "items": [
            {
              "sku": "SNAP-A",
              "summaries": [
                {
                  "marketplaceId": "ATVPDKIKX0DER", "asin": "B0863TXGM3", "productType": "HEADPHONES",
                  "conditionType": "used_good", "status": ["BUYABLE", "DISCOVERABLE"],
                  "itemName": "Sony WH-1000XM4 Wireless Headphones",
                  "createdDate": "2026-12-22T10:00:00Z", "lastUpdatedDate": "2026-12-22T11:00:00Z",
                  "mainImage": { "link": "https://m.media-amazon.com/images/I/abc.jpg", "height": 500, "width": 500 }
                }
              ],
              "issues": [],
              "offers": [
                { "marketplaceId": "ATVPDKIKX0DER", "offerType": "B2B", "price": { "currencyCode": "USD", "amount": "170.00" } },
                { "marketplaceId": "ATVPDKIKX0DER", "offerType": "B2C", "price": { "currencyCode": "USD", "amount": "189.99" } }
              ],
              "fulfillmentAvailability": [
                { "fulfillmentChannelCode": "AMAZON_NA", "quantity": 40 },
                { "fulfillmentChannelCode": "DEFAULT", "quantity": 2 }
              ]
            },
            {
              "sku": "SNAP-B",
              "summaries": [
                { "marketplaceId": "ATVPDKIKX0DER", "asin": "B08N5WRWNW", "productType": "CAMERA", "status": ["DISCOVERABLE"],
                  "itemName": "Canon camera", "createdDate": "2026-12-22T10:00:00Z", "lastUpdatedDate": "2026-12-22T11:00:00Z" }
              ],
              "issues": [
                { "code": "90220", "message": "'Item Weight' is required but not supplied.", "severity": "ERROR",
                  "attributeNames": ["item_weight"], "categories": ["MISSING_ATTRIBUTE"] }
              ]
            }
          ]
        }
        """;

    private const string Accepted = """{"sku":"SNAP-A","status":"ACCEPTED","submissionId":"7b1e4f92","issues":[]}""";
    private const string Invalid = """{"sku":"SNAP-A","status":"INVALID","submissionId":"7b1e4f93","issues":[{"code":"4000001","message":"The price is not valid.","severity":"ERROR","attributeNames":["purchasable_offer"]}]}""";

    // ── The record ───────────────────────────────────────────────────────────────────────────

    [Fact]
    public void The_table_is_added_beside_existing_ones_and_opening_it_twice_changes_nothing()
    {
        Run("CREATE TABLE flips (id INTEGER PRIMARY KEY, user_id INTEGER NOT NULL, title TEXT); INSERT INTO flips (user_id, title) VALUES (1, 'kept');");

        var store = new AmazonListingStore(_databasePath);
        store.NoteSubmission(Owner, "SNAP-A", "b0863txgm3", "Sony headphones", 189.99m, "USD", 2, "used_good", "", "offer", "sub-1");
        _ = new AmazonListingStore(_databasePath);

        Assert.Equal(1L, Count("SELECT COUNT(*) FROM flips"));
        var row = Assert.Single(store.List(Owner));
        Assert.Equal("B0863TXGM3", row.Asin);
        Assert.Equal(189.99m, row.Price);
        Assert.Equal(2, row.Quantity);
        Assert.Equal("", row.AmazonState);
    }

    [Fact]
    public void A_row_belongs_to_the_user_who_submitted_it()
    {
        var store = new AmazonListingStore(_databasePath);
        store.NoteSubmission(Owner, "SNAP-A", "B0863TXGM3", "Mine", 10m, "USD", 1, "new_new", "", "offer", "");
        store.NoteSubmission(7, "SNAP-A", "B08N5WRWNW", "Theirs", 20m, "USD", 5, "new_new", "", "offer", "");

        Assert.Equal("Mine", Assert.Single(store.List(Owner)).Title);
        Assert.Equal("Theirs", Assert.Single(store.List(7)).Title);
        Assert.Null(store.Find(8, "SNAP-A"));
    }

    [Fact]
    public void Deleting_the_account_removes_its_rows_because_the_table_has_a_user_id()
    {
        var users = new UserStore(_databasePath);
        var leaving = users.Create("leaving@example.com", "correct-horse-battery-staple", "Lee").User!;
        var staying = users.Create("staying@example.com", "another-long-password-here", "Sam").User!;
        var store = new AmazonListingStore(_databasePath);
        store.NoteSubmission(leaving.Id, "SNAP-A", "", "a", 1m, "USD", 1, "", "", "offer", "");
        store.NoteSubmission(staying.Id, "SNAP-B", "", "b", 1m, "USD", 1, "", "", "offer", "");

        Assert.True(new AccountDeletion(_databasePath, []).Delete(leaving.Id).Deleted);

        Assert.Empty(store.List(leaving.Id));
        Assert.Single(store.List(staying.Id));
    }

    [Fact]
    public void A_state_read_fills_what_Amazon_gave_and_keeps_what_it_did_not()
    {
        var store = new AmazonListingStore(_databasePath);
        store.NoteSubmission(Owner, "SNAP-A", "B0863TXGM3", "Typed title", 189.99m, "USD", 2, "used_good", "", "offer", "");

        // The listing-state route: statuses and a name, no price and no stock.
        store.NoteState(Owner, new AmazonListingSnapshot("SNAP-A", true, "B0863TXGM3", "Amazon's title", "HEADPHONES", "",
            ["DISCOVERABLE"], null, "", null, [], ""), carriesOffer: false);

        var row = store.Find(Owner, "SNAP-A")!;
        Assert.Equal("Amazon's title", row.Title);
        Assert.Equal("HEADPHONES", row.ProductType);
        Assert.Equal(189.99m, row.Price);
        Assert.Equal(2, row.Quantity);
        Assert.Equal("used_good", row.Condition);
        Assert.Equal("ok", row.AmazonState);
        Assert.Equal(["DISCOVERABLE"], row.Statuses);

        // A read for a SKU nobody recorded writes nothing.
        store.NoteState(Owner, AmazonListingSnapshot.Missing("NEVER-SENT"));
        Assert.Single(store.List(Owner));
    }

    [Fact]
    public void A_waiting_change_is_cleared_only_when_Amazon_shows_it()
    {
        var store = new AmazonListingStore(_databasePath);
        store.NoteSubmission(Owner, "SNAP-A", "B0863TXGM3", "t", 189.99m, "USD", 2, "used_good", "", "offer", "");
        store.NotePending(Owner, "SNAP-A", "price", "175.00");

        store.NoteState(Owner, Seen("SNAP-A", 189.99m, 2));
        Assert.Equal("price", store.Find(Owner, "SNAP-A")!.PendingKind);

        store.NoteState(Owner, Seen("SNAP-A", 175m, 2));
        var row = store.Find(Owner, "SNAP-A")!;
        Assert.Equal("", row.PendingKind);
        Assert.Equal("", row.PendingValue);
        Assert.Equal(175m, row.Price);
    }

    [Fact]
    public void A_removed_listing_leaves_the_list_once_Amazon_no_longer_has_it()
    {
        var store = new AmazonListingStore(_databasePath);
        store.NoteSubmission(Owner, "SNAP-A", "B0863TXGM3", "t", 189.99m, "USD", 2, "used_good", "", "offer", "");
        store.NotePending(Owner, "SNAP-A", "remove", "");

        store.NoteState(Owner, Seen("SNAP-A", 189.99m, 2));
        Assert.Equal("remove", Assert.Single(store.List(Owner)).PendingKind);

        store.NoteState(Owner, AmazonListingSnapshot.Missing("SNAP-A"));
        Assert.Empty(store.List(Owner));

        // Not found WITHOUT a removal waiting stays on the list: that is what a rejection looks like.
        store.NoteSubmission(Owner, "SNAP-B", "", "t", 1m, "USD", 1, "", "", "offer", "");
        store.NoteState(Owner, AmazonListingSnapshot.Missing("SNAP-B"));
        Assert.Equal("not_found", Assert.Single(store.List(Owner)).AmazonState);
    }

    // ── Reading Amazon's answers ─────────────────────────────────────────────────────────────

    [Fact]
    public void A_search_answer_is_read_for_the_consumer_price_and_the_stock_the_seller_ships()
    {
        var items = AmazonListingsRead.SearchItems(SearchTwo, Market)!;

        Assert.Equal(2, items.Count);
        var a = items[0];
        Assert.Equal("SNAP-A", a.Sku);
        Assert.Equal("B0863TXGM3", a.Asin);
        Assert.Equal("Sony WH-1000XM4 Wireless Headphones", a.Title);
        Assert.Equal("HEADPHONES", a.ProductType);
        Assert.Equal("used_good", a.Condition);
        Assert.Equal(["BUYABLE", "DISCOVERABLE"], a.Statuses);
        Assert.Equal(189.99m, a.Price);   // the B2C offer, not the B2B one before it
        Assert.Equal("USD", a.Currency);
        Assert.Equal(2, a.Quantity);      // DEFAULT, not the Amazon-fulfilled 40
        Assert.Equal("https://m.media-amazon.com/images/I/abc.jpg", a.ImageUrl);

        var b = items[1];
        Assert.Null(b.Price);
        Assert.Null(b.Quantity);
        var issue = Assert.Single(b.Issues);
        Assert.True(issue.IsError);
        Assert.Equal(["item_weight"], issue.AttributeNames);
    }

    [Theory]
    [InlineData("")]
    [InlineData("not json")]
    [InlineData("[]")]
    [InlineData("""{"errors":[{"code":"Unauthorized"}]}""")]
    public void A_body_that_is_not_a_search_answer_is_not_read_as_an_empty_one(string body)
    {
        Assert.Null(AmazonListingsRead.SearchItems(body, Market));
    }

    [Fact]
    public void The_search_path_names_the_skus_and_asks_for_price_and_stock()
    {
        var path = AmazonListingsRead.SearchPath("A1SELLERTOKEN", Market, ["SNAP-A", "SNAP B/2"]);

        Assert.StartsWith("/listings/2021-08-01/items/A1SELLERTOKEN?", path, StringComparison.Ordinal);
        Assert.Contains("identifiers=SNAP-A,SNAP%20B%2F2", path, StringComparison.Ordinal);
        Assert.Contains("identifiersType=SKU", path, StringComparison.Ordinal);
        Assert.Contains("includedData=summaries%2Cissues%2Coffers%2CfulfillmentAvailability", path, StringComparison.Ordinal);
        Assert.Contains("pageSize=20", path, StringComparison.Ordinal);
        Assert.False(AmazonListingsRead.Searchable("A,B"));
    }

    // ── The list ─────────────────────────────────────────────────────────────────────────────

    [Fact]
    public async Task With_nothing_recorded_Amazon_is_not_asked()
    {
        var amazon = new StubAmazon();
        var answer = await Service(amazon).ListAsync(Owner);

        Assert.Equal("ok", answer.Status);
        Assert.Empty(answer.Listings);
        Assert.Empty(amazon.Requests);
    }

    [Fact]
    public async Task The_record_is_merged_with_one_search_and_only_reads_are_made()
    {
        var amazon = new StubAmazon((200, SearchTwo));
        var service = Service(amazon);
        service.Store.NoteSubmission(Owner, "SNAP-A", "B0863TXGM3", "typed", 199m, "USD", 1, "used_good", "", "offer", "");
        service.Store.NoteSubmission(Owner, "SNAP-B", "", "typed b", 50m, "USD", 3, "new_new", "CAMERA", "product", "");

        var answer = await service.ListAsync(Owner);

        Assert.Equal("ok", answer.Status);
        Assert.Equal("search", answer.Source);
        var sent = Assert.Single(amazon.Requests);
        Assert.Equal(HttpMethod.Get, sent.Method);
        Assert.Contains("/listings/2021-08-01/items/A1SELLERTOKEN?", sent.Url, StringComparison.Ordinal);

        var a = answer.Listings.Single(l => l.Record.Sku == "SNAP-A");
        Assert.True(a.Fresh);
        Assert.Equal(189.99m, a.Record.Price);       // Amazon's, not the 199 that was typed
        Assert.Equal(2, a.Record.Quantity);

        var b = answer.Listings.Single(l => l.Record.Sku == "SNAP-B");
        Assert.Equal(50m, b.Record.Price);           // Amazon gave none, so the recorded one stays
        Assert.Equal(3, b.Record.Quantity);
        Assert.Equal("B08N5WRWNW", b.Record.Asin);

        var json = JsonSerializer.SerializeToElement(AmazonListingsEndpoints.Describe(answer)).GetProperty("listings");
        var first = json.EnumerateArray().Single(l => l.GetProperty("sku").GetString() == "SNAP-A");
        Assert.Equal("Amazon reports BUYABLE and DISCOVERABLE.", first.GetProperty("statusLine").GetString());
        Assert.True(first.GetProperty("amazonSaysBuyable").GetBoolean());
        Assert.Equal("https://www.amazon.com/dp/B0863TXGM3", first.GetProperty("url").GetString());
        var second = json.EnumerateArray().Single(l => l.GetProperty("sku").GetString() == "SNAP-B");
        Assert.Equal("Amazon reports 1 error on this SKU.", second.GetProperty("statusLine").GetString());
        Assert.False(second.GetProperty("amazonSaysBuyable").GetBoolean());
        Assert.Equal(1, second.GetProperty("counts").GetProperty("errors").GetInt32());
    }

    [Fact]
    public async Task A_sku_missing_from_the_search_is_asked_about_directly_before_it_is_called_missing()
    {
        // Search knows SNAP-A only. SNAP-B is then read on its own and Amazon says 404.
        var onlyA = SearchTwo.Replace("\"sku\": \"SNAP-B\"", "\"sku\": \"SOMEBODY-ELSES\"", StringComparison.Ordinal);
        var amazon = new StubAmazon((200, onlyA), (404, """{"errors":[{"code":"NOT_FOUND"}]}"""));
        var service = Service(amazon);
        service.Store.NoteSubmission(Owner, "SNAP-A", "", "a", 1m, "USD", 1, "", "", "offer", "");
        service.Store.NoteSubmission(Owner, "SNAP-B", "", "b", 1m, "USD", 1, "", "", "offer", "");

        var answer = await service.ListAsync(Owner);

        Assert.Equal("ok", answer.Status);
        Assert.Equal("search+per_sku", answer.Source);
        Assert.Equal(2, amazon.Requests.Count);
        Assert.Contains("/items/A1SELLERTOKEN/SNAP-B?", amazon.Requests[1].Url, StringComparison.Ordinal);
        Assert.Equal("not_found", answer.Listings.Single(l => l.Record.Sku == "SNAP-B").Record.AmazonState);
        // A listing in the search answer that this app did not record is not added to the list.
        Assert.Equal(2, answer.Listings.Count);
    }

    [Theory]
    [InlineData(403)]
    [InlineData(404)]
    [InlineData(400)]
    public async Task When_Amazon_refuses_the_search_each_sku_is_read_on_its_own_with_a_pause_between(int refusal)
    {
        var item = """{"sku":"X","summaries":[{"marketplaceId":"ATVPDKIKX0DER","asin":"B0863TXGM3","productType":"HEADPHONES","status":["BUYABLE"],"itemName":"n"}],"offers":[{"marketplaceId":"ATVPDKIKX0DER","offerType":"B2C","price":{"currencyCode":"USD","amount":"12.50"}}],"fulfillmentAvailability":[{"fulfillmentChannelCode":"DEFAULT","quantity":4}]}""";
        var amazon = new StubAmazon((refusal, "{}"), (200, item), (200, item));
        var service = Service(amazon);
        var pauses = new List<TimeSpan>();
        service.Wait = (time, _) => { pauses.Add(time); return Task.CompletedTask; };
        service.Store.NoteSubmission(Owner, "SNAP-A", "", "a", 1m, "USD", 1, "", "", "offer", "");
        service.Store.NoteSubmission(Owner, "SNAP-B", "", "b", 1m, "USD", 1, "", "", "offer", "");

        var answer = await service.ListAsync(Owner);

        Assert.Equal("ok", answer.Status);
        Assert.Equal("per_sku", answer.Source);
        Assert.Equal(3, amazon.Requests.Count);
        Assert.All(amazon.Requests, r => Assert.Equal(HttpMethod.Get, r.Method));
        Assert.Equal([AmazonListingsService.Pace, AmazonListingsService.Pace], pauses);
        Assert.All(answer.Listings, l => { Assert.Equal(12.50m, l.Record.Price); Assert.Equal(4, l.Record.Quantity); });
    }

    [Fact]
    public async Task A_429_stops_the_reads_and_the_list_shows_what_was_recorded()
    {
        var amazon = new StubAmazon((429, "{}"));
        var service = Service(amazon);
        service.Store.NoteSubmission(Owner, "SNAP-A", "B0863TXGM3", "a", 9m, "USD", 1, "", "", "offer", "");

        var answer = await service.ListAsync(Owner);

        Assert.Equal("unavailable", answer.Status);
        Assert.Single(amazon.Requests);
        var row = Assert.Single(answer.Listings);
        Assert.False(row.Fresh);
        Assert.Equal(9m, row.Record.Price);
        Assert.Contains("limiting", answer.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task With_no_connection_the_record_is_shown_and_Amazon_is_not_asked()
    {
        var amazon = new StubAmazon();
        var service = Service(amazon, sellerId: "");
        service.Store.NoteSubmission(Owner, "SNAP-A", "B0863TXGM3", "a", 9m, "USD", 1, "", "", "offer", "");

        var answer = await service.ListAsync(Owner);

        Assert.Equal("not_configured", answer.Status);
        Assert.Single(answer.Listings);
        Assert.Empty(amazon.Requests);
    }

    // ── Changes. Against the stub only. ──────────────────────────────────────────────────────

    [Fact]
    public async Task A_price_change_sends_Amazons_documented_merge_and_is_then_awaiting_Amazon()
    {
        var amazon = new StubAmazon((200, Accepted));
        var service = Service(amazon);
        service.Store.NoteSubmission(Owner, "SNAP-A", "B0863TXGM3", "a", 189.99m, "USD", 2, "used_good", "", "offer", "");

        var result = await service.ChangePriceAsync(Owner, new AmazonListingChange { Sku = "SNAP-A", Price = 175m });

        Assert.Equal("submitted", result.State);
        Assert.True(result.AwaitingAmazon);
        Assert.Equal("Price change submitted, awaiting Amazon.", result.Headline);

        var sent = Assert.Single(amazon.Requests);
        Assert.Equal(HttpMethod.Patch, sent.Method);
        Assert.Contains("/listings/2021-08-01/items/A1SELLERTOKEN/SNAP-A?marketplaceIds=ATVPDKIKX0DER", sent.Url, StringComparison.Ordinal);
        Assert.Equal(
            """{"productType":"PRODUCT","patches":[{"op":"merge","path":"/attributes/purchasable_offer","value":[{"currency":"USD","audience":"ALL","marketplace_id":"ATVPDKIKX0DER","our_price":[{"schedule":[{"value_with_tax":175}]}]}]}]}""",
            sent.Body);

        // The seller id is not in what is handed back.
        Assert.DoesNotContain("A1SELLERTOKEN", result.Call!.Url, StringComparison.Ordinal);

        var row = service.Store.Find(Owner, "SNAP-A")!;
        Assert.Equal("price", row.PendingKind);
        Assert.Equal("175.00", row.PendingValue);
        Assert.Equal(189.99m, row.Price);   // unchanged until Amazon shows the new one
    }

    [Fact]
    public async Task A_quantity_change_sends_only_the_sellers_own_channel()
    {
        var amazon = new StubAmazon((200, Accepted));
        var service = Service(amazon);
        service.Store.NoteSubmission(Owner, "SNAP-A", "B0863TXGM3", "a", 189.99m, "USD", 2, "used_good", "", "offer", "");

        var result = await service.ChangeQuantityAsync(Owner, new AmazonListingChange { Sku = "SNAP-A", Quantity = 0 });

        Assert.Equal("submitted", result.State);
        Assert.Equal("Quantity change submitted, awaiting Amazon.", result.Headline);
        var sent = Assert.Single(amazon.Requests);
        Assert.Equal(HttpMethod.Patch, sent.Method);
        Assert.Equal(
            """{"productType":"PRODUCT","patches":[{"op":"merge","path":"/attributes/fulfillment_availability","value":[{"fulfillment_channel_code":"DEFAULT","quantity":0}]}]}""",
            sent.Body);
        Assert.Equal("0", service.Store.Find(Owner, "SNAP-A")!.PendingValue);
    }

    [Fact]
    public async Task A_removal_sends_one_delete_and_a_second_is_refused_while_it_waits()
    {
        var amazon = new StubAmazon((200, Accepted));
        var service = Service(amazon);
        service.Store.NoteSubmission(Owner, "SNAP-A", "B0863TXGM3", "a", 189.99m, "USD", 2, "used_good", "", "offer", "");

        var result = await service.RemoveAsync(Owner, "SNAP-A");

        Assert.Equal("submitted", result.State);
        Assert.Equal("Removal submitted, awaiting Amazon.", result.Headline);
        var sent = Assert.Single(amazon.Requests);
        Assert.Equal(HttpMethod.Delete, sent.Method);
        Assert.Equal("", sent.Body);
        Assert.Contains("/items/A1SELLERTOKEN/SNAP-A?", sent.Url, StringComparison.Ordinal);

        var again = await service.RemoveAsync(Owner, "SNAP-A");
        var price = await service.ChangePriceAsync(Owner, new AmazonListingChange { Sku = "SNAP-A", Price = 5m });
        Assert.Equal("blocked", again.State);
        Assert.Equal("blocked", price.State);
        Assert.Single(amazon.Requests);
    }

    [Fact]
    public async Task Without_the_production_agreement_nothing_is_sent()
    {
        var amazon = new StubAmazon();
        var service = Service(amazon, consented: false);
        service.Store.NoteSubmission(Owner, "SNAP-A", "B0863TXGM3", "a", 189.99m, "USD", 2, "used_good", "", "offer", "");

        var price    = await service.ChangePriceAsync(Owner, new AmazonListingChange { Sku = "SNAP-A", Price = 175m });
        var quantity = await service.ChangeQuantityAsync(Owner, new AmazonListingChange { Sku = "SNAP-A", Quantity = 1 });
        var remove   = await service.RemoveAsync(Owner, "SNAP-A");

        Assert.All(new[] { price, quantity, remove }, r =>
        {
            Assert.Equal("not_configured", r.State);
            Assert.False(r.AwaitingAmazon);
        });
        Assert.Empty(amazon.Requests);
        Assert.Equal("", service.Store.Find(Owner, "SNAP-A")!.PendingKind);
    }

    [Fact]
    public async Task A_sku_this_user_did_not_submit_here_is_never_touched()
    {
        var amazon = new StubAmazon();
        var service = Service(amazon);
        service.Store.NoteSubmission(7, "SNAP-A", "B0863TXGM3", "somebody else's", 1m, "USD", 1, "", "", "offer", "");

        var price  = await service.ChangePriceAsync(Owner, new AmazonListingChange { Sku = "SNAP-A", Price = 175m });
        var remove = await service.RemoveAsync(Owner, "ANY-OTHER-SKU-ON-THE-ACCOUNT");

        Assert.Equal("blocked", price.State);
        Assert.Equal("blocked", remove.State);
        Assert.Empty(amazon.Requests);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("0")]
    [InlineData("-3")]
    [InlineData("19.999")]
    public async Task A_price_that_is_missing_or_not_a_price_is_not_sent(string? text)
    {
        var amazon = new StubAmazon();
        var service = Service(amazon);
        service.Store.NoteSubmission(Owner, "SNAP-A", "B0863TXGM3", "a", 189.99m, "USD", 2, "used_good", "", "offer", "");
        decimal? price = text is null ? null : decimal.Parse(text, System.Globalization.CultureInfo.InvariantCulture);

        var result = await service.ChangePriceAsync(Owner, new AmazonListingChange { Sku = "SNAP-A", Price = price });

        Assert.Equal("blocked", result.State);
        Assert.Empty(amazon.Requests);
    }

    [Theory]
    [InlineData(null)]
    [InlineData(-1)]
    public async Task A_quantity_that_is_missing_or_negative_is_not_sent(int? quantity)
    {
        var amazon = new StubAmazon();
        var service = Service(amazon);
        service.Store.NoteSubmission(Owner, "SNAP-A", "B0863TXGM3", "a", 189.99m, "USD", 2, "used_good", "", "offer", "");

        var result = await service.ChangeQuantityAsync(Owner, new AmazonListingChange { Sku = "SNAP-A", Quantity = quantity });

        Assert.Equal("blocked", result.State);
        Assert.Empty(amazon.Requests);
    }

    [Fact]
    public async Task A_change_Amazon_rejects_is_reported_as_rejected_and_nothing_is_left_waiting()
    {
        var amazon = new StubAmazon((200, Invalid));
        var service = Service(amazon);
        service.Store.NoteSubmission(Owner, "SNAP-A", "B0863TXGM3", "a", 189.99m, "USD", 2, "used_good", "", "offer", "");

        var result = await service.ChangePriceAsync(Owner, new AmazonListingChange { Sku = "SNAP-A", Price = 175m });

        Assert.Equal("rejected", result.State);
        Assert.False(result.AwaitingAmazon);
        Assert.Contains("The price is not valid.", result.Headline, StringComparison.Ordinal);
        Assert.Equal("", service.Store.Find(Owner, "SNAP-A")!.PendingKind);
    }

    [Fact]
    public async Task No_sentence_about_a_change_claims_more_than_Amazon_said()
    {
        var amazon = new StubAmazon((200, Accepted), (200, Accepted), (200, Accepted));
        var service = Service(amazon);
        service.Store.NoteSubmission(Owner, "SNAP-A", "B0863TXGM3", "a", 189.99m, "USD", 2, "used_good", "", "offer", "");
        service.Store.NoteSubmission(Owner, "SNAP-B", "B0863TXGM3", "b", 189.99m, "USD", 2, "used_good", "", "offer", "");

        var sentences = new List<string>();
        foreach (var result in new[]
        {
            await service.ChangePriceAsync(Owner, new AmazonListingChange { Sku = "SNAP-A", Price = 175m }),
            await service.ChangeQuantityAsync(Owner, new AmazonListingChange { Sku = "SNAP-A", Quantity = 1 }),
            await service.RemoveAsync(Owner, "SNAP-B"),
        })
        {
            sentences.Add(result.Headline);
            sentences.Add(result.NextAction);
        }
        var listed = JsonSerializer.Serialize(AmazonListingsEndpoints.Describe(
            new AmazonListingsAnswer("ok", "", "record", "", service.Store.List(Owner).Select(r => new AmazonListedItem(r, false)).ToList())));
        sentences.Add(listed);

        foreach (var sentence in sentences)
            foreach (var word in AmazonSubmissionWords.ForbiddenWords.Concat(["success", "listed on", "removed from Amazon", "updated on Amazon"]))
                Assert.DoesNotContain(word, sentence, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("Removal submitted, awaiting Amazon.", listed, StringComparison.Ordinal);
    }

    [Fact]
    public void Forgetting_a_row_is_only_for_a_sku_Amazon_does_not_have_and_sends_nothing()
    {
        var amazon = new StubAmazon();
        var service = Service(amazon);
        service.Store.NoteSubmission(Owner, "SNAP-A", "", "a", 1m, "USD", 1, "", "", "offer", "");
        service.Store.NoteSubmission(Owner, "SNAP-B", "", "b", 1m, "USD", 1, "", "", "offer", "");
        service.Store.NoteState(Owner, AmazonListingSnapshot.Missing("SNAP-B"));

        Assert.False(service.Forget(Owner, "SNAP-A").Done);
        Assert.False(service.Forget(Owner, "NOT-MINE").Done);
        Assert.True(service.Forget(Owner, "SNAP-B").Done);

        Assert.Equal("SNAP-A", Assert.Single(service.Store.List(Owner)).Sku);
        Assert.Empty(amazon.Requests);
    }

    // ── Stand-ins ────────────────────────────────────────────────────────────────────────────

    private static AmazonListingSnapshot Seen(string sku, decimal price, int quantity) =>
        new(sku, true, "B0863TXGM3", "t", "HEADPHONES", "used_good", ["BUYABLE"], price, "USD", quantity, [], "");

    private AmazonListingsService Service(StubAmazon amazon, bool consented = true, string sellerId = "A1SELLERTOKEN")
    {
        var options = new AmazonOptions
        {
            ClientId = "amzn1.application-oa2-client.stub", ClientSecret = "amzn1.oa2-cs.v1.NotARealSecret",
            RefreshToken = "Atzr|NotARealRefreshToken", MarketplaceId = Market, SellerId = sellerId,
            Sandbox = false, ProductionConsentAt = consented ? "2026-12-22 12:00:00Z" : "",
        };
        var log = new ActionLog();
        return new AmazonListingsService(new AmazonService(options, new StubFactory(amazon), log), new AmazonListingStore(_databasePath), log)
        {
            Wait = (_, _) => Task.CompletedTask,
        };
    }

    private void Run(string sql)
    {
        using var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = _databasePath }.ToString());
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        command.ExecuteNonQuery();
    }

    private long Count(string sql)
    {
        using var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = _databasePath }.ToString());
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        return (long)command.ExecuteScalar()!;
    }

    private sealed record Sent(HttpMethod Method, string Url, string Body);

    /// <summary>Stands in for Amazon. A host other than Amazon's own API or sign-in fails the test.</summary>
    private sealed class StubAmazon(params (int Status, string Body)[] answers) : HttpMessageHandler
    {
        private readonly Queue<(int Status, string Body)> _answers = new(answers);

        public List<Sent> Requests { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var url = request.RequestUri!.AbsoluteUri;

            if (url.StartsWith(AmazonEndpoints.LwaTokenUrl, StringComparison.Ordinal))
                return Json(200, """{"access_token":"Atza|StubAccessToken","token_type":"bearer","expires_in":3600}""");

            var sentBody = request.Content is null ? "" : await request.Content.ReadAsStringAsync(cancellationToken);
            Requests.Add(new Sent(request.Method, url, sentBody));

            var (status, body) = _answers.Count > 0 ? _answers.Dequeue() : (500, "{}");
            return Json(status, body);
        }

        private static HttpResponseMessage Json(int status, string body) =>
            new((HttpStatusCode)status) { Content = new StringContent(body, Encoding.UTF8, "application/json") };
    }

    private sealed class StubFactory(StubAmazon handler) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(handler, disposeHandler: false);
    }
}
