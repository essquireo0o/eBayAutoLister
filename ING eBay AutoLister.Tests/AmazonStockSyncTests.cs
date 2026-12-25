using System.Net;
using System.Text;
using ING_eBay_AutoLister.Models;
using ING_eBay_AutoLister.Services;
using Microsoft.Data.Sqlite;

namespace ING_eBay_AutoLister.Tests;

/// <summary>
/// One item on eBay and on Amazon must not sell twice: the decision, the record, reading Amazon's
/// orders, and the sync run. Amazon is a stub at the HTTP layer and eBay is a stand-in throughout:
/// no request here reaches either. The owner gate on the routes is proven in
/// <see cref="AmazonOwnerGateTests"/>.
/// </summary>
public class AmazonStockSyncTests : IDisposable
{
    private const string Market = "ATVPDKIKX0DER";
    private const long Owner = 1;
    private const string EbayItem = "256123456789";

    private static readonly DateTimeOffset Noon = new(2026, 12, 22, 12, 0, 0, TimeSpan.Zero);

    private readonly string _folder = Path.Combine(Path.GetTempPath(), "ing-amazon-stock-sync-tests", Guid.NewGuid().ToString("N"));
    private readonly string _databasePath;

    public AmazonStockSyncTests()
    {
        Directory.CreateDirectory(_folder);
        _databasePath = Path.Combine(_folder, "ing_listing_engine.db");
    }

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        try { Directory.Delete(_folder, recursive: true); } catch { /* a temp folder */ }
    }

    // ── The decision ─────────────────────────────────────────────────────────────────────────

    [Fact]
    public void The_only_one_sold_on_Amazon_ends_the_eBay_listing()
    {
        var decision = StockSyncDecision.Decide(new("amazon", 1, false), new("ebay", 1, true));

        Assert.Equal(new StockDecision("end", 0, "sold_out"), decision);
    }

    [Fact]
    public void The_only_one_sold_on_eBay_sets_the_Amazon_quantity_to_zero()
    {
        var decision = StockSyncDecision.Decide(new("ebay", 1, false), new("amazon", 1, true));

        Assert.Equal(new StockDecision("set_quantity", 0, "sold_out"), decision);
    }

    [Theory]
    [InlineData("amazon", "ebay", 5, 2, 3)]
    [InlineData("ebay", "amazon", 5, 2, 3)]
    [InlineData("amazon", "ebay", 2, 1, 1)]
    [InlineData("ebay", "amazon", 10, 9, 1)]
    public void Some_of_several_sold_lowers_the_other_side_by_that_many(string soldOn, string other, int has, int sold, int left)
    {
        var decision = StockSyncDecision.Decide(new(soldOn, sold, false), new(other, has, true));

        Assert.Equal(new StockDecision("set_quantity", left, "lowered"), decision);
    }

    [Theory]
    [InlineData("amazon", "ebay", "end")]
    [InlineData("ebay", "amazon", "set_quantity")]
    public void More_sold_than_the_other_side_has_stops_at_zero_never_below(string soldOn, string other, string action)
    {
        var decision = StockSyncDecision.Decide(new(soldOn, 4, false), new(other, 3, true));

        Assert.Equal(action, decision.Action);
        Assert.Equal(0, decision.NewQuantity);
    }

    [Theory]
    [InlineData(0, true)]     // nothing left for sale
    [InlineData(3, false)]    // ended, or being removed
    [InlineData(0, false)]
    public void A_listing_that_is_already_out_of_stock_or_ended_is_left_alone(int has, bool active)
    {
        var decision = StockSyncDecision.Decide(new("amazon", 1, false), new("ebay", has, active));

        Assert.Equal(new StockDecision("none", null, "already_out_of_stock"), decision);
    }

    [Fact]
    public void A_sale_of_a_sku_that_is_not_linked_changes_nothing()
    {
        var decision = StockSyncDecision.Decide(new("amazon", 1, false), null);

        Assert.Equal(new StockDecision("none", null, "unlinked"), decision);
    }

    [Theory]
    [InlineData("amazon", "ebay")]
    [InlineData("ebay", "amazon")]
    public void A_cancelled_order_changes_nothing(string soldOn, string other)
    {
        var decision = StockSyncDecision.Decide(new(soldOn, 1, true), new(other, 1, true));

        Assert.Equal(new StockDecision("none", null, "cancelled"), decision);
    }

    [Fact]
    public void A_quantity_nobody_has_read_is_not_worked_out_from_nothing()
    {
        var decision = StockSyncDecision.Decide(new("ebay", 1, false), new("amazon", null, true));

        Assert.Equal(new StockDecision("none", null, "quantity_unknown"), decision);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    public void A_sale_of_nothing_changes_nothing(int sold)
    {
        Assert.Equal("none", StockSyncDecision.Decide(new("amazon", sold, false), new("ebay", 2, true)).Action);
    }

    [Fact]
    public void A_sale_never_changes_the_listing_it_sold_from()
    {
        Assert.Equal(new StockDecision("none", null, "same_marketplace"),
            StockSyncDecision.Decide(new("ebay", 1, false), new("ebay", 2, true)));
    }

    // ── The record ───────────────────────────────────────────────────────────────────────────

    [Fact]
    public void The_tables_are_added_beside_existing_ones_and_the_switch_starts_off()
    {
        Run("CREATE TABLE flips (id INTEGER PRIMARY KEY, user_id INTEGER NOT NULL, title TEXT); INSERT INTO flips (user_id, title) VALUES (1, 'kept');");

        var store = Store();
        _ = Store();

        Assert.Equal(1L, Count("SELECT COUNT(*) FROM flips"));
        Assert.False(store.SyncEnabled(Owner));
        Assert.Empty(store.Links(Owner));
        Assert.Empty(store.Sales(Owner));
    }

    [Fact]
    public void The_switch_belongs_to_one_user_and_moves_only_when_told()
    {
        var store = Store();

        store.SetSyncEnabled(Owner, true);
        store.NoteOrdersRead(Owner);

        Assert.True(store.SyncEnabled(Owner));
        Assert.False(store.SyncEnabled(7));

        store.SetSyncEnabled(Owner, false);
        Assert.False(store.SyncEnabled(Owner));
        Assert.NotEqual("", store.OrdersReadAt(Owner));
    }

    [Fact]
    public void A_link_keeps_the_eBay_item_or_the_draft_and_refuses_anything_that_is_neither()
    {
        var store = Store();

        Assert.True(store.NoteLink(Owner, "SNAP-A", EbayItem, ""));
        Assert.True(store.NoteLink(Owner, "SNAP-B", "", "work-abc_123"));
        Assert.False(store.NoteLink(Owner, "SNAP-C", "", ""));
        Assert.False(store.NoteLink(Owner, "SNAP-D", "not-a-number", "has spaces; DROP TABLE"));
        Assert.False(store.NoteLink(Owner, "", EbayItem, ""));

        var links = store.Links(Owner).ToDictionary(l => l.Sku);
        Assert.Equal(2, links.Count);
        Assert.Equal(EbayItem, links["SNAP-A"].EbayItemId);
        Assert.Equal("work-abc_123", links["SNAP-B"].DraftKey);
        Assert.Empty(store.Links(7));
    }

    [Fact]
    public void A_draft_that_goes_up_on_eBay_gets_its_item_number_and_a_known_one_is_not_overwritten()
    {
        var store = Store();
        store.NoteLink(Owner, "SNAP-B", "", "work-abc");
        store.NoteLink(Owner, "SNAP-A", EbayItem, "work-abc");

        Assert.Equal(1, store.AttachEbayItem(Owner, "work-abc", "256999999999"));
        Assert.Equal(0, store.AttachEbayItem(Owner, "work-abc", "256111111111"));
        Assert.Equal(0, store.AttachEbayItem(7, "work-abc", "256111111111"));

        var links = store.Links(Owner).ToDictionary(l => l.Sku);
        Assert.Equal("256999999999", links["SNAP-B"].EbayItemId);
        Assert.Equal(EbayItem, links["SNAP-A"].EbayItemId);
    }

    [Fact]
    public void Deleting_the_account_removes_its_links_sales_decisions_and_switch()
    {
        var users = new UserStore(_databasePath);
        var leaving = users.Create("leaving@example.com", "correct-horse-battery-staple", "Lee").User!;
        var staying = users.Create("staying@example.com", "another-long-password-here", "Sam").User!;
        var store = Store();
        foreach (var id in new[] { leaving.Id, staying.Id })
        {
            store.NoteLink(id, "SNAP-A", EbayItem, "");
            store.NoteOrder(id, new("902-1", Stamp(1), "Unshipped"));
            store.NoteLines(id, "902-1", [new("item-1", "SNAP-A", 1, 84.50m, "USD")], "Unshipped");
            store.NoteEvent(id, new("amazon", "902-1", "item-1", "SNAP-A", EbayItem, 1, "none", null, "off", "switch_off", "", ""));
            store.SetSyncEnabled(id, true);
        }

        Assert.True(new AccountDeletion(_databasePath, []).Delete(leaving.Id).Deleted);

        Assert.Empty(store.Links(leaving.Id));
        Assert.Empty(store.Sales(leaving.Id));
        Assert.Empty(store.Events(leaving.Id));
        Assert.False(store.SyncEnabled(leaving.Id));
        Assert.Single(store.Links(staying.Id));
        Assert.Single(store.Sales(staying.Id));
        Assert.Single(store.Events(staying.Id));
        Assert.True(store.SyncEnabled(staying.Id));
    }

    // ── Reading Amazon's answer ──────────────────────────────────────────────────────────────

    /// <summary>A getOrders answer in the shape of Amazon's published model, with the buyer fields a real one carries.</summary>
    private static string OrdersBody(string status = "Unshipped", string nextToken = "", string orderId = "902-3159896-1390916") => $$"""
        {
          "payload": {
            "NextToken": "{{nextToken}}",
            "Orders": [
              {
                "AmazonOrderId": "{{orderId}}",
                "PurchaseDate": "2026-12-22T13:00:00Z",
                "LastUpdateDate": "2026-12-22T13:05:00Z",
                "OrderStatus": "{{status}}",
                "FulfillmentChannel": "MFN",
                "NumberOfItemsShipped": 0,
                "NumberOfItemsUnshipped": 1,
                "MarketplaceId": "ATVPDKIKX0DER",
                "OrderTotal": { "CurrencyCode": "USD", "Amount": "91.26" },
                "BuyerInfo": { "BuyerEmail": "buyer-secret@marketplace.amazon.com", "BuyerName": "Pat Buyer" },
                "ShippingAddress": { "Name": "Pat Buyer", "AddressLine1": "1 Secret Street", "City": "Springfield", "PostalCode": "99999", "Phone": "555-0100" }
              }
            ]
          }
        }
        """;

    private static string ItemsBody(string sku = "SNAP-A", int quantity = 1, string price = "84.50", string orderId = "902-3159896-1390916") => $$"""
        {
          "payload": {
            "AmazonOrderId": "{{orderId}}",
            "OrderItems": [
              {
                "ASIN": "B0863TXGM3", "SellerSKU": "{{sku}}", "OrderItemId": "68828574383266",
                "Title": "Sony WH-1000XM4 Wireless Headphones",
                "QuantityOrdered": {{quantity}}, "QuantityShipped": 0,
                {{(price.Length > 0 ? $$"""
                "ItemPrice": { "CurrencyCode": "USD", "Amount": "{{price}}" },
                """ : "")}}
                "BuyerInfo": { "GiftMessageText": "For Pat, love Sam" }
              }
            ]
          }
        }
        """;

    [Fact]
    public void An_order_is_read_as_its_id_date_and_status_and_nothing_else()
    {
        var (orders, next) = AmazonOrdersRead.Orders(OrdersBody(nextToken: "abc"))!.Value;

        Assert.Equal(new AmazonOrderHeader("902-3159896-1390916", "2026-12-22T13:00:00Z", "Unshipped"), Assert.Single(orders));
        Assert.Equal("abc", next);
    }

    [Fact]
    public void An_order_line_is_read_as_its_id_sku_quantity_and_item_price()
    {
        var (lines, next) = AmazonOrdersRead.Items(ItemsBody(quantity: 2, price: "169.00"))!.Value;

        Assert.Equal(new AmazonOrderLine("68828574383266", "SNAP-A", 2, 169.00m, "USD"), Assert.Single(lines));
        Assert.Equal("", next);
    }

    [Fact]
    public void A_pending_line_has_no_price_and_is_not_given_one()
    {
        var line = Assert.Single(AmazonOrdersRead.Items(ItemsBody(price: ""))!.Value.Items);

        Assert.Null(line.ItemPrice);
        Assert.Equal("", line.Currency);
    }

    [Theory]
    [InlineData("")]
    [InlineData("not json")]
    [InlineData("[]")]
    [InlineData("""{"errors":[{"code":"Unauthorized"}]}""")]
    public void A_body_that_is_not_an_answer_is_not_read_as_no_orders(string body)
    {
        Assert.Null(AmazonOrdersRead.Orders(body));
        Assert.Null(AmazonOrdersRead.Items(body));
    }

    [Fact]
    public void The_orders_request_names_the_marketplace_and_a_date_thirty_days_back()
    {
        var path = AmazonOrdersRead.OrdersPath(Market, Noon.AddDays(-30));

        Assert.Equal("/orders/v0/orders?MarketplaceIds=ATVPDKIKX0DER&CreatedAfter=2026-11-22T12%3A00%3A00Z&MaxResultsPerPage=100", path);
        Assert.Equal("/orders/v0/orders/902-1/orderItems", AmazonOrdersRead.ItemsPath("902-1"));
    }

    // ── Reading orders from (a stub of) Amazon ───────────────────────────────────────────────

    [Fact]
    public async Task Orders_and_their_lines_are_read_with_GETs_only_two_seconds_apart()
    {
        var amazon = new StubAmazon((200, OrdersBody()), (200, ItemsBody()));
        var pauses = new List<TimeSpan>();
        var service = Sales(amazon, pauses);

        var read = await service.ReadAsync(Owner);

        Assert.Equal(new AmazonSalesRead("ok", "", 1, 1, 0), read);
        Assert.All(amazon.Requests, r => Assert.Equal(HttpMethod.Get, r.Method));
        Assert.Equal(2, amazon.Requests.Count);
        Assert.Contains("/orders/v0/orders?MarketplaceIds=ATVPDKIKX0DER&CreatedAfter=2026-11-22T12%3A00%3A00Z", amazon.Requests[0].Url);
        Assert.EndsWith("/orders/v0/orders/902-3159896-1390916/orderItems", amazon.Requests[1].Url);
        Assert.Equal([TimeSpan.FromSeconds(2)], pauses);

        var sale = Assert.Single(service.Store.Sales(Owner));
        Assert.Equal(new AmazonSale("902-3159896-1390916", "68828574383266", "2026-12-22T13:00:00Z", "Unshipped", "SNAP-A", 1, 84.50m, "USD"), sale);
        Assert.NotEqual("", service.Store.OrdersReadAt(Owner));
    }

    [Fact]
    public async Task Nothing_about_the_buyer_reaches_the_database()
    {
        var amazon = new StubAmazon((200, OrdersBody()), (200, ItemsBody()));
        await Sales(amazon).ReadAsync(Owner);

        SqliteConnection.ClearAllPools();
        var stored = Encoding.UTF8.GetString(File.ReadAllBytes(_databasePath));

        Assert.Contains("902-3159896-1390916", stored);   // the read did write
        foreach (var secret in new[] { "Pat Buyer", "Secret Street", "buyer-secret", "555-0100", "Springfield", "99999", "For Pat", "Sony WH-1000XM4", "91.26" })
            Assert.DoesNotContain(secret, stored);
    }

    [Fact]
    public async Task A_second_read_does_not_ask_again_for_lines_it_already_has()
    {
        var amazon = new StubAmazon((200, OrdersBody()), (200, ItemsBody()), (200, OrdersBody("Shipped")));
        var service = Sales(amazon);

        await service.ReadAsync(Owner);
        var again = await service.ReadAsync(Owner);

        Assert.Equal(new AmazonSalesRead("ok", "", 1, 0, 0), again);
        Assert.Equal(3, amazon.Requests.Count);
        Assert.Equal("Shipped", Assert.Single(service.Store.Sales(Owner)).Status);
    }

    [Fact]
    public async Task A_pending_order_is_read_again_once_it_is_no_longer_pending_and_then_has_its_price()
    {
        var amazon = new StubAmazon((200, OrdersBody("Pending")), (200, ItemsBody(price: "")), (200, OrdersBody("Unshipped")), (200, ItemsBody()));
        var service = Sales(amazon);

        await service.ReadAsync(Owner);
        var pending = Assert.Single(service.Store.Sales(Owner));
        Assert.True(pending.Pending);
        Assert.Null(pending.ItemPrice);

        await service.ReadAsync(Owner);
        var paid = Assert.Single(service.Store.Sales(Owner));
        Assert.Equal("Unshipped", paid.Status);
        Assert.Equal(84.50m, paid.ItemPrice);
        Assert.Equal(4, amazon.Requests.Count);
    }

    [Fact]
    public async Task A_cancelled_order_nobody_read_is_not_asked_about()
    {
        var amazon = new StubAmazon((200, OrdersBody("Canceled")));
        var service = Sales(amazon);

        var read = await service.ReadAsync(Owner);

        Assert.Equal("ok", read.Status);
        Assert.Single(amazon.Requests);
        Assert.Empty(service.Store.Sales(Owner));
    }

    [Fact]
    public async Task A_second_page_of_orders_is_asked_for_with_the_token()
    {
        var amazon = new StubAmazon((200, OrdersBody(nextToken: "tok+en/1")), (200, OrdersBody("Canceled", orderId: "902-0000000-0000002")), (200, ItemsBody()));
        var service = Sales(amazon);

        var read = await service.ReadAsync(Owner);

        Assert.Equal(2, read.OrdersSeen);
        Assert.EndsWith("/orders/v0/orders?MarketplaceIds=ATVPDKIKX0DER&NextToken=tok%2Ben%2F1", amazon.Requests[1].Url);
    }

    [Fact]
    public async Task A_429_stops_the_read_at_once()
    {
        var amazon = new StubAmazon((200, OrdersBody()), (429, "{}"), (200, ItemsBody()));
        var service = Sales(amazon);

        var read = await service.ReadAsync(Owner);

        Assert.Equal("partial", read.Status);
        Assert.Contains("limiting requests", read.Message);
        Assert.Equal(1, read.Remaining);
        Assert.Equal(2, amazon.Requests.Count);
        Assert.Empty(service.Store.Sales(Owner));
    }

    [Fact]
    public async Task A_refusal_says_the_application_may_lack_the_role_and_asks_once()
    {
        var amazon = new StubAmazon((403, """{"errors":[{"code":"Unauthorized","message":"Access to requested resource is denied."}]}"""));
        var service = Sales(amazon);

        var read = await service.ReadAsync(Owner);

        Assert.Equal("not_allowed", read.Status);
        Assert.Contains("roles may not include orders", read.Message);
        Assert.Single(amazon.Requests);
        Assert.Equal("", service.Store.OrdersReadAt(Owner));
    }

    [Fact]
    public async Task No_more_than_ten_orders_have_their_lines_read_in_one_go()
    {
        var store = Store();
        for (var i = 0; i < 13; i++) store.NoteOrder(Owner, new($"902-{i:D2}", Stamp(1), "Unshipped"));
        var answers = new List<(int, string)> { (200, """{"payload":{"Orders":[]}}""") };
        for (var i = 0; i < 13; i++) answers.Add((200, ItemsBody()));
        var amazon = new StubAmazon([.. answers]);

        var read = await Sales(amazon).ReadAsync(Owner);

        Assert.Equal("partial", read.Status);
        Assert.Equal(10, read.OrdersRead);
        Assert.Equal(3, read.Remaining);
        Assert.Equal(11, amazon.Requests.Count);
    }

    [Fact]
    public async Task With_no_Amazon_connection_nothing_is_asked()
    {
        var amazon = new StubAmazon();

        var read = await Sales(amazon, sellerId: "").ReadAsync(Owner);

        Assert.Equal("not_configured", read.Status);
        Assert.Empty(amazon.Requests);
    }

    // ── The sync run ─────────────────────────────────────────────────────────────────────────

    [Fact]
    public async Task With_the_switch_off_a_sale_is_noted_and_nothing_is_read_or_changed_anywhere()
    {
        var amazon = new StubAmazon();
        var ebay = new FakeEbay((EbayItem, 1, 49.99m));
        var sync = Sync(amazon, ebay);
        Linked(sync, quantity: 3);
        AmazonSold(sync.Store, "902-1", "SNAP-A", 1);

        var made = await sync.RunAsync(Owner, [EbaySold("11-1", "line-1", EbayItem, 1)]);

        Assert.Equal(["amazon", "ebay"], made.Select(e => e.Source));
        Assert.All(made, e => Assert.Equal("off", e.Outcome));
        Assert.Empty(ebay.Calls);
        Assert.Empty(amazon.Requests);
        Assert.Equal("Sold on Amazon. Stock sync is off, so your eBay listing was not changed.", StockSyncService.Line(made[0]));
        Assert.Equal("Sold on eBay. Stock sync is off, so your Amazon quantity was not changed.", StockSyncService.Line(made[1]));
    }

    [Fact]
    public async Task A_sale_noted_while_the_switch_was_off_is_not_acted_on_when_it_is_turned_on_later()
    {
        var ebay = new FakeEbay((EbayItem, 1, 49.99m));
        var sync = Sync(new StubAmazon(), ebay);
        Linked(sync);
        AmazonSold(sync.Store, "902-1", "SNAP-A", 1);
        await sync.RunAsync(Owner, []);

        sync.Store.SetSyncEnabled(Owner, true);
        var made = await sync.RunAsync(Owner, []);

        Assert.Empty(made);
        Assert.Empty(ebay.Calls);
    }

    [Fact]
    public async Task The_only_one_sold_on_Amazon_ends_the_linked_eBay_listing()
    {
        var ebay = new FakeEbay((EbayItem, 1, 49.99m));
        var sync = Sync(new StubAmazon(), ebay, on: true);
        Linked(sync);
        AmazonSold(sync.Store, "902-1", "SNAP-A", 1);

        var made = await sync.RunAsync(Owner, []);

        var e = Assert.Single(made);
        Assert.Equal(("end", "sent"), (e.Action, e.Outcome));
        Assert.Equal(["read", $"end {EbayItem}"], ebay.Calls);
        Assert.Equal("Sold on Amazon. The eBay listing was ended.", StockSyncService.Line(e));
    }

    [Fact]
    public async Task Two_of_five_sold_on_Amazon_lowers_the_eBay_listing_to_three_at_its_own_price()
    {
        var ebay = new FakeEbay((EbayItem, 5, 49.99m));
        var sync = Sync(new StubAmazon(), ebay, on: true);
        Linked(sync);
        AmazonSold(sync.Store, "902-1", "SNAP-A", 2);

        var made = await sync.RunAsync(Owner, []);

        Assert.Equal(["read", $"set {EbayItem} 3 at 49.99"], ebay.Calls);
        Assert.Equal("Sold on Amazon. eBay quantity lowered to 3.", StockSyncService.Line(Assert.Single(made)));
    }

    [Fact]
    public async Task Two_Amazon_orders_in_one_run_come_off_one_after_the_other()
    {
        var ebay = new FakeEbay((EbayItem, 3, 20m));
        var sync = Sync(new StubAmazon(), ebay, on: true);
        Linked(sync);
        AmazonSold(sync.Store, "902-1", "SNAP-A", 1, hour: 13);
        AmazonSold(sync.Store, "902-2", "SNAP-A", 2, hour: 14);

        await sync.RunAsync(Owner, []);

        Assert.Equal(["read", $"set {EbayItem} 2 at 20.00", $"end {EbayItem}"], ebay.Calls);
    }

    [Fact]
    public async Task Each_sale_is_decided_once_however_often_the_sync_runs()
    {
        var ebay = new FakeEbay((EbayItem, 5, 20m));
        var amazon = new StubAmazon((200, Accepted));
        var sync = Sync(amazon, ebay, on: true);
        Linked(sync, quantity: 4);
        AmazonSold(sync.Store, "902-1", "SNAP-A", 1);
        var ebaySales = new[] { EbaySold("11-1", "line-1", EbayItem, 1) };

        Assert.Equal(2, (await sync.RunAsync(Owner, ebaySales)).Count);
        Assert.Empty(await sync.RunAsync(Owner, ebaySales));
        Assert.Empty(await sync.RunAsync(Owner, ebaySales));

        Assert.Equal(["read", $"set {EbayItem} 4 at 20.00"], ebay.Calls);
        Assert.Single(amazon.Requests);
    }

    [Fact]
    public async Task An_eBay_listing_that_already_ended_is_left_alone()
    {
        var ebay = new FakeEbay();
        var sync = Sync(new StubAmazon(), ebay, on: true);
        Linked(sync);
        AmazonSold(sync.Store, "902-1", "SNAP-A", 1);

        var e = Assert.Single(await sync.RunAsync(Owner, []));

        Assert.Equal(("none", "none", "already_out_of_stock"), (e.Action, e.Outcome, e.Reason));
        Assert.Equal(["read"], ebay.Calls);
    }

    [Fact]
    public async Task A_sale_of_a_sku_with_no_link_is_not_decided_at_all()
    {
        var ebay = new FakeEbay((EbayItem, 1, 20m));
        var amazon = new StubAmazon();
        var sync = Sync(amazon, ebay, on: true);
        Linked(sync);
        AmazonSold(sync.Store, "902-1", "OTHER-SKU", 1);

        var made = await sync.RunAsync(Owner, [EbaySold("11-1", "line-1", "256000000001", 1)]);

        Assert.Empty(made);
        Assert.Empty(ebay.Calls);
        Assert.Empty(amazon.Requests);
    }

    [Fact]
    public async Task A_cancelled_order_changes_nothing_on_either_side()
    {
        var ebay = new FakeEbay((EbayItem, 1, 20m));
        var amazon = new StubAmazon();
        var sync = Sync(amazon, ebay, on: true);
        Linked(sync, quantity: 1);
        AmazonSold(sync.Store, "902-1", "SNAP-A", 1, status: "Canceled");

        var made = await sync.RunAsync(Owner, [EbaySold("11-1", "line-1", EbayItem, 1, status: "cancelled")]);

        Assert.Equal(2, made.Count);
        Assert.All(made, e => Assert.Equal(("none", "none", "cancelled"), (e.Action, e.Outcome, e.Reason)));
        Assert.All(made, e => Assert.Equal("Order cancelled. Nothing was changed.", StockSyncService.Line(e)));
        Assert.Empty(ebay.Calls);
        Assert.Empty(amazon.Requests);
    }

    [Fact]
    public async Task A_sale_from_before_the_two_were_linked_is_ignored()
    {
        var ebay = new FakeEbay((EbayItem, 1, 20m));
        var amazon = new StubAmazon();
        var sync = Sync(amazon, ebay, on: true);
        Linked(sync, quantity: 2);                                   // linked at noon
        AmazonSold(sync.Store, "902-1", "SNAP-A", 1, hour: 9);

        var made = await sync.RunAsync(Owner, [EbaySold("11-1", "line-1", EbayItem, 1, hour: 9)]);

        Assert.Empty(made);
        Assert.Empty(ebay.Calls);
        Assert.Empty(amazon.Requests);
    }

    [Fact]
    public async Task A_change_eBay_refused_is_reported_and_never_sent_again()
    {
        var ebay = new FakeEbay((EbayItem, 1, 20m)) { FailWrites = true };
        var sync = Sync(new StubAmazon(), ebay, on: true);
        Linked(sync);
        AmazonSold(sync.Store, "902-1", "SNAP-A", 1);

        var e = Assert.Single(await sync.RunAsync(Owner, []));
        ebay.FailWrites = false;
        var again = await sync.RunAsync(Owner, []);

        Assert.Equal("failed", e.Outcome);
        Assert.Equal("Sold on Amazon. The eBay listing could not be changed. Check it on eBay.", StockSyncService.Line(e));
        Assert.Empty(again);
        Assert.Equal(["read", $"end {EbayItem}"], ebay.Calls);
    }

    [Fact]
    public async Task When_eBay_cannot_be_read_the_sale_stays_undecided_for_the_next_run()
    {
        var ebay = new FakeEbay((EbayItem, 1, 20m)) { FailReads = true };
        var sync = Sync(new StubAmazon(), ebay, on: true);
        Linked(sync);
        AmazonSold(sync.Store, "902-1", "SNAP-A", 1);

        Assert.Empty(await sync.RunAsync(Owner, []));
        ebay.FailReads = false;
        var e = Assert.Single(await sync.RunAsync(Owner, []));

        Assert.Equal(("end", "sent"), (e.Action, e.Outcome));
    }

    [Fact]
    public async Task A_link_made_from_a_draft_gets_its_eBay_item_once_the_engine_knows_it()
    {
        var ebay = new FakeEbay((EbayItem, 2, 20m));
        var sync = Sync(new StubAmazon(), ebay, on: true);
        sync.Store.Clock = () => Noon;
        sync.Store.NoteLink(Owner, "SNAP-A", "", "work-abc");
        sync.Store.Clock = () => Noon.AddHours(6);
        AmazonSold(sync.Store, "902-1", "SNAP-A", 1);

        var made = await sync.RunAsync(Owner, [], key => key == "work-abc" ? EbayItem : null);

        Assert.Equal(EbayItem, Assert.Single(sync.Store.Links(Owner)).EbayItemId);
        Assert.Equal(["read", $"set {EbayItem} 1 at 20.00"], ebay.Calls);
        Assert.Equal("sent", Assert.Single(made).Outcome);
    }

    [Fact]
    public async Task A_sale_of_an_item_whose_eBay_listing_is_not_known_changes_nothing()
    {
        var ebay = new FakeEbay((EbayItem, 2, 20m));
        var sync = Sync(new StubAmazon(), ebay, on: true);
        sync.Store.Clock = () => Noon;
        sync.Store.NoteLink(Owner, "SNAP-A", "", "work-abc");
        sync.Store.Clock = () => Noon.AddHours(6);
        AmazonSold(sync.Store, "902-1", "SNAP-A", 1);

        var e = Assert.Single(await sync.RunAsync(Owner, [], _ => null));

        Assert.Equal(("none", "ebay_listing_unknown"), (e.Outcome, e.Reason));
        Assert.Empty(ebay.Calls);
    }

    [Fact]
    public async Task One_of_three_sold_on_eBay_submits_an_Amazon_quantity_of_two()
    {
        var amazon = new StubAmazon((200, Accepted));
        var ebay = new FakeEbay((EbayItem, 2, 20m));
        var sync = Sync(amazon, ebay, on: true);
        Linked(sync, quantity: 3);

        var e = Assert.Single(await sync.RunAsync(Owner, [EbaySold("11-1", "line-1", EbayItem, 1)]));

        var sent = Assert.Single(amazon.Requests);
        Assert.Equal(HttpMethod.Patch, sent.Method);
        Assert.EndsWith("/listings/2021-08-01/items/A1SELLERTOKEN/SNAP-A?marketplaceIds=ATVPDKIKX0DER", sent.Url.Split("&")[0]);
        Assert.Contains("\"quantity\":2", sent.Body.Replace(" ", ""));
        Assert.Contains("fulfillment_availability", sent.Body);
        Assert.Equal(("set_quantity", 2, "sent"), (e.Action, e.NewQuantity, e.Outcome));
        Assert.Equal("Sold on eBay. Amazon quantity change to 2 submitted, awaiting Amazon.", StockSyncService.Line(e));
        Assert.Empty(ebay.Calls);   // eBay took its own unit off; only Amazon is told
    }

    [Fact]
    public async Task The_only_one_sold_on_eBay_submits_an_Amazon_quantity_of_zero_not_a_removal()
    {
        var amazon = new StubAmazon((200, Accepted));
        var sync = Sync(amazon, new FakeEbay(), on: true);
        Linked(sync, quantity: 1);

        await sync.RunAsync(Owner, [EbaySold("11-1", "line-1", EbayItem, 1)]);

        var sent = Assert.Single(amazon.Requests);
        Assert.Equal(HttpMethod.Patch, sent.Method);
        Assert.Contains("\"quantity\":0", sent.Body.Replace(" ", ""));
    }

    [Fact]
    public async Task Two_eBay_sales_in_a_row_take_two_off_Amazon_while_the_first_change_is_still_waiting()
    {
        var amazon = new StubAmazon((200, Accepted), (200, Accepted));
        var sync = Sync(amazon, new FakeEbay(), on: true);
        Linked(sync, quantity: 3);

        await sync.RunAsync(Owner, [EbaySold("11-1", "line-1", EbayItem, 1, hour: 13), EbaySold("11-2", "line-2", EbayItem, 1, hour: 14)]);

        Assert.Equal(2, amazon.Requests.Count);
        Assert.Contains("\"quantity\":2", amazon.Requests[0].Body.Replace(" ", ""));
        Assert.Contains("\"quantity\":1", amazon.Requests[1].Body.Replace(" ", ""));
    }

    [Fact]
    public async Task Without_the_production_agreement_an_eBay_sale_sends_nothing_to_Amazon()
    {
        var amazon = new StubAmazon();
        var sync = Sync(amazon, new FakeEbay(), on: true, consented: false);
        Linked(sync, quantity: 3);

        var e = Assert.Single(await sync.RunAsync(Owner, [EbaySold("11-1", "line-1", EbayItem, 1)]));

        Assert.Equal("failed", e.Outcome);
        Assert.Empty(amazon.Requests);
    }

    [Fact]
    public async Task An_Amazon_listing_that_is_already_at_zero_or_being_removed_is_left_alone()
    {
        var amazon = new StubAmazon((200, Accepted));
        var sync = Sync(amazon, new FakeEbay(), on: true);
        Linked(sync, quantity: 0);

        var e = Assert.Single(await sync.RunAsync(Owner, [EbaySold("11-1", "line-1", EbayItem, 1)]));

        Assert.Equal(("none", "already_out_of_stock"), (e.Outcome, e.Reason));
        Assert.Empty(amazon.Requests);
    }

    [Fact]
    public async Task An_Amazon_quantity_that_was_never_read_is_not_guessed()
    {
        var amazon = new StubAmazon();
        var sync = Sync(amazon, new FakeEbay(), on: true);
        Linked(sync, quantity: null);

        var e = Assert.Single(await sync.RunAsync(Owner, [EbaySold("11-1", "line-1", EbayItem, 1)]));

        Assert.Equal(("none", "quantity_unknown"), (e.Outcome, e.Reason));
        Assert.Empty(amazon.Requests);
    }

    [Fact]
    public async Task A_sale_logged_by_hand_is_not_an_eBay_sale()
    {
        var amazon = new StubAmazon();
        var sync = Sync(amazon, new FakeEbay(), on: true);
        Linked(sync, quantity: 3);
        var manual = EbaySold("", "", EbayItem, 1);
        manual.Source = "manual";

        Assert.Empty(await sync.RunAsync(Owner, [manual]));
        Assert.Empty(amazon.Requests);
    }

    // ── Stand-ins ────────────────────────────────────────────────────────────────────────────

    private const string Accepted = """{"sku":"SNAP-A","status":"ACCEPTED","submissionId":"7b1e4f92","issues":[]}""";

    private static string Stamp(int hoursAfterNoon) => AmazonSalesStore.Stamp(Noon.AddHours(hoursAfterNoon));

    private AmazonSalesStore Store() => new(_databasePath) { Clock = () => Noon.AddHours(6) };

    private AmazonService Amazon(StubAmazon amazon, bool consented = true, string sellerId = "A1SELLERTOKEN") =>
        new(new AmazonOptions
        {
            ClientId = "amzn1.application-oa2-client.stub", ClientSecret = "amzn1.oa2-cs.v1.NotARealSecret",
            RefreshToken = "Atzr|NotARealRefreshToken", MarketplaceId = Market, SellerId = sellerId,
            Sandbox = false, ProductionConsentAt = consented ? "2026-12-22 12:00:00Z" : "",
        }, new StubFactory(amazon), new ActionLog());

    private AmazonSalesService Sales(StubAmazon amazon, List<TimeSpan>? pauses = null, string sellerId = "A1SELLERTOKEN") =>
        new(Amazon(amazon, sellerId: sellerId), new AmazonSalesStore(_databasePath) { Clock = () => Noon }, new ActionLog())
        {
            Wait = (pause, _) => { pauses?.Add(pause); return Task.CompletedTask; },
        };

    private StockSyncService Sync(StubAmazon amazon, FakeEbay ebay, bool on = false, bool consented = true)
    {
        var log = new ActionLog();
        var listings = new AmazonListingStore(_databasePath) { Clock = () => Noon };
        var store = Store();
        if (on) store.SetSyncEnabled(Owner, true);
        return new StockSyncService(store, listings,
            new AmazonListingsService(Amazon(amazon, consented), listings, log) { Wait = (_, _) => Task.CompletedTask }, ebay, log);
    }

    /// <summary>SNAP-A is on Amazon (as last read, with this quantity) and came from the eBay listing. Linked at noon.</summary>
    private void Linked(StockSyncService sync, int? quantity = 1)
    {
        var listings = new AmazonListingStore(_databasePath) { Clock = () => Noon };
        listings.NoteSubmission(Owner, "SNAP-A", "B0863TXGM3", "Sony headphones", 84.50m, "USD", quantity, "used_good", "", "offer", "sub-1");
        if (quantity is { } q)
            listings.NoteState(Owner, new AmazonListingSnapshot("SNAP-A", true, "B0863TXGM3", "Sony headphones", "HEADPHONES", "used_good",
                ["BUYABLE"], 84.50m, "USD", q, [], ""));

        sync.Store.Clock = () => Noon;
        sync.Store.NoteLink(Owner, "SNAP-A", EbayItem, "");
        sync.Store.Clock = () => Noon.AddHours(6);
    }

    private static void AmazonSold(AmazonSalesStore store, string orderId, string sku, int quantity, string status = "Unshipped", int hour = 13)
    {
        store.NoteOrder(Owner, new(orderId, AmazonSalesStore.Stamp(new DateTimeOffset(2026, 12, 22, hour, 0, 0, TimeSpan.Zero)), status));
        store.NoteLines(Owner, orderId, [new("item-" + orderId, sku, quantity, 84.50m * quantity, "USD")], status);
    }

    private static FlipRecord EbaySold(string orderId, string lineId, string listingId, int quantity, string status = "paid", int hour = 13) => new()
    {
        Source = "ebay", OrderId = orderId, LineItemId = lineId, ListingId = listingId, Title = "Sony headphones",
        SoldUtc = new DateTimeOffset(2026, 12, 22, hour, 0, 0, TimeSpan.Zero), Quantity = quantity, SalePrice = 49.99m, Status = status,
    };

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

    /// <summary>Stands in for eBay. Records what it was asked to do; nothing leaves the process.</summary>
    private sealed class FakeEbay(params (string ItemId, int Quantity, decimal Price)[] active) : IStockSyncEbay
    {
        public List<string> Calls { get; } = [];
        public bool FailReads { get; set; }
        public bool FailWrites { get; set; }

        public Task<IReadOnlyDictionary<string, EbayStock>> ActiveAsync(CancellationToken ct)
        {
            Calls.Add("read");
            if (FailReads) { Calls.Remove("read"); throw new InvalidOperationException("eBay is not connected."); }
            return Task.FromResult<IReadOnlyDictionary<string, EbayStock>>(
                active.ToDictionary(a => a.ItemId, a => new EbayStock(a.ItemId, a.Quantity, a.Price)));
        }

        public Task SetQuantityAsync(EbayStock listing, int quantity)
        {
            Calls.Add(FormattableString.Invariant($"set {listing.ItemId} {quantity} at {listing.Price:0.00}"));
            return FailWrites ? throw new InvalidOperationException("eBay refused.") : Task.CompletedTask;
        }

        public Task EndAsync(string itemId)
        {
            Calls.Add($"end {itemId}");
            return FailWrites ? throw new InvalidOperationException("eBay refused.") : Task.CompletedTask;
        }
    }

    private sealed record Sent(HttpMethod Method, string Url, string Body);

    /// <summary>Stands in for Amazon. Every request is recorded; answers come from the queue.</summary>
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
