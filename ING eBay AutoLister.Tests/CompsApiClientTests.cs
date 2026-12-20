using System.Net;
using System.Text;
using System.Text.Json;
using ING_eBay_AutoLister.Services;
using Xunit;

namespace ING_eBay_AutoLister.Tests;

/// <summary>
/// CompsAPI as the live sold-price source: reading its answer, and the lookup preferring it when a
/// key is configured.
/// </summary>
[Collection(PooledSqliteTests.Name)]
public class CompsApiClientTests
{
    private static JsonElement Item(string json) => JsonDocument.Parse(json).RootElement.Clone();

    // Shaped exactly like the real API's answer, verified against it 2026-12-20.
    private const string Page = """
        {"ok":true,"query":"dewalt dcd771 drill","page":1,"ms":527,"no_results":false,"count":2,
         "next_page":true,"days":90,"size":100,"source":"ebay","site":"US",
         "items":[
          {"item_id":"407388710873","title":"DeWalt Compact 20V Max Li-Ion 1/2-in Drill/Driver DCD771 w/ Charger",
           "last_sold":"2026-12-20T03:41:00Z","price":50.0,"units_sold":1,"total_sales":50.0,
           "format":"FIXED_PRICE","bids":0,"ended_at":"2026-12-20T03:41:30.000Z","shipping_cost":null,
           "free_shipping_pct":100.0,"url":"https://www.ebay.com/itm/407388710873?nordt=true",
           "image":"https://i.ebayimg.com/x/$_1.JPG","us_sale":true,"best_offer":false},
          {"item_id":"137877019795","title":"DeWalt DCD771 Drill USED","last_sold":"2026-11-29T01:58:00Z",
           "price":99,"units_sold":1,"total_sales":99,"format":"AUCTION","bids":3,
           "shipping_cost":37.13,"free_shipping_pct":0,"url":"https://www.ebay.com/itm/137877019795?nordt=true",
           "image":"https://i.ebayimg.com/y/$_57.PNG","us_sale":true,"condition":"used"}
         ]}
        """;

    [Fact]
    public void Parse_reads_the_sales_into_storable_rows()
    {
        var fetch = CompsApiClient.Parse(Page, 200);

        Assert.True(fetch.Ok);
        Assert.Equal(2, fetch.Rows.Count);

        var first = fetch.Rows[0];
        Assert.Equal("407388710873", first.ItemId);
        Assert.Equal(50.0m, first.Price);
        Assert.Equal(0m, first.Shipping);              // every sale on the listing shipped free
        Assert.Equal("2026-12-20", first.SoldDate);
        Assert.Equal("", first.Condition);             // the API only says on a filtered search
        Assert.Contains("\"format\":\"FIXED_PRICE\"", first.RawJson);

        var second = fetch.Rows[1];
        Assert.Equal(37.13m, second.Shipping);
        Assert.Equal("Pre-Owned", second.Condition);   // the wording the stored listings use
        Assert.Equal("2026-11-29", second.SoldDate);
    }

    [Fact]
    public void Unknown_shipping_stays_unknown()
    {
        Assert.Null(CompsApiClient.ShippingOf(Item("""{"shipping_cost":null,"free_shipping_pct":0}""")));
        Assert.Null(CompsApiClient.ShippingOf(Item("""{}""")));
        Assert.Equal(0m, CompsApiClient.ShippingOf(Item("""{"shipping_cost":null,"free_shipping_pct":100}""")));
    }

    [Fact]
    public void A_refusal_or_a_broken_body_is_a_failure_not_an_empty_market()
    {
        Assert.False(CompsApiClient.Parse("""{"ok": false, "error": "q required (max 300 chars)"}""", 400).Ok);
        Assert.False(CompsApiClient.Parse("<html>bad gateway</html>", 200).Ok);

        var empty = CompsApiClient.Parse("""{"ok":true,"count":0,"no_results":true,"items":[]}""", 200);
        Assert.True(empty.Ok);
        Assert.Empty(empty.Rows);
    }

    [Fact]
    public void Rows_without_an_id_or_a_price_are_dropped()
    {
        var fetch = CompsApiClient.Parse(
            """{"ok":true,"items":[{"item_id":"","title":"x","price":5},{"item_id":"1","title":"x","price":null},{"item_id":"2","title":"x","price":7}]}""", 200);
        Assert.Single(fetch.Rows);
        Assert.Equal("2", fetch.Rows[0].ItemId);
    }

    [Fact]
    public void A_long_search_has_a_wider_one_and_a_short_search_does_not()
    {
        var wider = CompsApiClient.WiderQuery("DeWalt DCD771 20V MAX Cordless Drill Driver Kit with Battery and Charger Yellow");
        Assert.NotNull(wider);
        Assert.StartsWith("DeWalt DCD771", wider, StringComparison.OrdinalIgnoreCase);
        Assert.True(wider!.Split(' ').Length < 8);

        Assert.Null(CompsApiClient.WiderQuery("DeWalt DCD771"));
    }

    [Fact]
    public async Task The_key_travels_as_a_bearer_header_and_an_empty_long_search_is_asked_once_more()
    {
        var urls = new List<string>();
        using var handler = new StubHandler(request =>
        {
            Assert.Equal("Bearer", request.Headers.Authorization?.Scheme);
            Assert.Equal("a-comps-key", request.Headers.Authorization?.Parameter);
            Assert.DoesNotContain("a-comps-key", request.RequestUri!.ToString(), StringComparison.Ordinal);
            urls.Add(Uri.UnescapeDataString(request.RequestUri!.Query));
            return Json(urls.Count == 1 ? """{"ok":true,"count":0,"items":[]}""" : Page);
        });
        var client = new CompsApiClient(new StubFactory(handler),
            new CredentialsStore(new StubCredentials(compsKey: "Bearer a-comps-key")), new ActionLog());

        var fetch = await client.SearchSoldAsync("DeWalt DCD771 20V MAX Cordless Drill Driver Kit with Battery and Charger Yellow");

        Assert.True(fetch.Ok);
        Assert.Equal(2, fetch.Rows.Count);
        Assert.Equal(2, urls.Count);
        Assert.Contains("site=US", urls[0], StringComparison.Ordinal);
        Assert.Contains("best_offer=1", urls[0], StringComparison.Ordinal);
        Assert.True(urls[1].Length < urls[0].Length, "the second ask is on fewer words");
    }

    [Fact]
    public void The_lookup_uses_CompsApi_when_its_key_is_set_and_files_the_rows()
    {
        var folder = Path.Combine(Path.GetTempPath(), $"compsapi_{Guid.NewGuid():N}");
        Directory.CreateDirectory(folder);
        try
        {
            var hosts = new List<string>();
            using var handler = new StubHandler(request => { hosts.Add(request.RequestUri!.Host); return Json(Page); });
            var factory = new StubFactory(handler);
            var credentials = new CredentialsStore(new StubCredentials(compsKey: "a-comps-key", ninjaKey: "a-ninja-key"));
            var store = new LiveCompsStore(new ExternalMarketplaceDb(Path.Combine(folder, "comps.db")), new ActionLog());
            var now = new DateTimeOffset(2026, 12, 20, 12, 0, 0, TimeSpan.Zero);
            var lookup = new LiveCompsLookup(
                new OpenWebNinjaClient(factory, credentials, new ActionLog()), store,
                new LiveCompsBudget(new LiveCompsUsageStore(Path.Combine(folder, "app.db")), UserScope.Desktop, 10, true, () => now),
                new ActionLog(),
                new CompsApiClient(factory, credentials, new ActionLog()));

            Assert.Equal("CompsAPI", lookup.SourceName);

            var run = lookup.Start("dewalt dcd771 drill");
            var deadline = DateTime.UtcNow.AddSeconds(20);
            while (!run.Finished && DateTime.UtcNow < deadline) Thread.Sleep(15);

            Assert.Equal("ok", run.Outcome);
            Assert.Equal(2, run.RowsFound);
            Assert.Equal(2, run.RowsNew);
            Assert.Equal(["api.compsapi.com"], hosts);
            Assert.Equal(2, store.StoredRowCount("dewalt dcd771 drill"));
        }
        finally
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            try { Directory.Delete(folder, recursive: true); } catch { /* a held file is not a failure */ }
        }
    }

    [Fact]
    public void Without_a_CompsApi_key_the_lookup_stays_on_the_older_source()
    {
        using var handler = new StubHandler(_ => Json(Page));
        var factory = new StubFactory(handler);
        var credentials = new CredentialsStore(new StubCredentials(compsKey: "", ninjaKey: "a-ninja-key"));
        var lookup = new LiveCompsLookup(
            new OpenWebNinjaClient(factory, credentials, new ActionLog()),
            new LiveCompsStore(new ExternalMarketplaceDb(Path.Combine(Path.GetTempPath(), $"unused_{Guid.NewGuid():N}.db")), new ActionLog()),
            LiveCompsBudget.Off, new ActionLog(),
            new CompsApiClient(factory, credentials, new ActionLog()));

        Assert.Equal("OpenWebNinja", lookup.SourceName);
    }

    private sealed class StubHandler(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) =>
            Task.FromResult(respond(request));
    }

    private sealed class StubFactory(HttpMessageHandler handler) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(handler, disposeHandler: false);
    }

    private sealed class StubCredentials(string compsKey, string ninjaKey = "") : ICredentialsSource
    {
        private readonly Credentials _data = new() { CompsApiKey = compsKey, OpenWebNinjaApiKey = ninjaKey };
        public Credentials Read() => _data;
        public void Write(Credentials data) { }
        public bool IsProtectingUnreadableData => false;
    }

    private static HttpResponseMessage Json(string body) => new(HttpStatusCode.OK)
    {
        Content = new StringContent(body, Encoding.UTF8, "application/json"),
    };
}
