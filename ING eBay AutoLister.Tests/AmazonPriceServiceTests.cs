using System.Net;
using System.Text;
using ING_eBay_AutoLister.Services;

namespace ING_eBay_AutoLister.Tests;

// Amazon asking prices for SnapWorth. No network: Amazon is a stub that answers by path, so the tests pin what is
// asked (which API, which ASINs, which condition) and how each answer shape is read.
public class AmazonPriceServiceTests
{
    private const string Catalog = """
        {"numberOfResults":3,"items":[
          {"asin":"B0CHX1W1XY","summaries":[{"marketplaceId":"ATVPDKIKX0DER","brand":"Apple","itemName":"Apple AirPods Pro (2nd Generation) Wireless Earbuds"}]},
          {"asin":"B0CASE00001","summaries":[{"marketplaceId":"ATVPDKIKX0DER","itemName":"Silicone Case for AirPods Pro 2nd Generation"}]},
          {"asin":"B0NOTITLE01","summaries":[{"marketplaceId":"ATVPDKIKX0DER"}]}
        ]}
        """;

    private const string Competitive = """
        {"payload":[
          {"ASIN":"B0CHX1W1XY","status":"Success","Product":{"CompetitivePricing":{"CompetitivePrices":[
            {"CompetitivePriceId":"1","condition":"New","subcondition":"New","Price":{"LandedPrice":{"CurrencyCode":"USD","Amount":189.99},"ListingPrice":{"CurrencyCode":"USD","Amount":189.99},"Shipping":{"CurrencyCode":"USD","Amount":0.00}}},
            {"CompetitivePriceId":"2","condition":"Used","subcondition":"Good","Price":{"LandedPrice":{"CurrencyCode":"USD","Amount":121.50}}}
          ]}}},
          {"ASIN":"B0FAILED001","status":"ClientError"}
        ]}
        """;

    private const string Offers = """
        {"payload":{"ASIN":"B0CHX1W1XY","status":"Success","ItemCondition":"Used","Summary":{"TotalOfferCount":7,
          "LowestPrices":[
            {"condition":"used","fulfillmentChannel":"Merchant","ListingPrice":{"CurrencyCode":"USD","Amount":99.00},"Shipping":{"CurrencyCode":"USD","Amount":5.99}},
            {"condition":"used","fulfillmentChannel":"Amazon","LandedPrice":{"CurrencyCode":"USD","Amount":118.00}},
            {"condition":"new","fulfillmentChannel":"Amazon","LandedPrice":{"CurrencyCode":"USD","Amount":185.00}},
            {"condition":"used","fulfillmentChannel":"Merchant","LandedPrice":{"CurrencyCode":"CAD","Amount":140.00}}
          ],
          "BuyBoxPrices":[{"condition":"Used","LandedPrice":{"CurrencyCode":"USD","Amount":121.50}}]}}}
        """;

    [Fact]
    public void Parser_reads_catalog_hits_that_have_an_asin_and_a_title()
    {
        var hits = AmazonPriceParser.CatalogMatches(Catalog);
        Assert.Equal(["B0CHX1W1XY", "B0CASE00001"], hits.Select(h => h.Asin));
        Assert.Empty(AmazonPriceParser.CatalogMatches("{}"));
    }

    [Fact]
    public void Parser_separates_new_from_used_and_ignores_other_currencies()
    {
        Assert.Equal([189.99m], AmazonPriceParser.CompetitivePrices(Competitive, used: false));
        Assert.Equal([121.50m], AmazonPriceParser.CompetitivePrices(Competitive, used: true));
        // Listing + shipping when Amazon gives no landed price; the CAD offer is not a US price.
        Assert.Equal([104.99m, 118.00m, 121.50m], AmazonPriceParser.OfferPrices(Offers, used: true));
        Assert.Equal([185.00m], AmazonPriceParser.OfferPrices(Offers, used: false));
        Assert.Empty(AmazonPriceParser.OfferPrices("""{"errors":[{"code":"InvalidInput"}]}""", used: true));
    }

    [Fact]
    public async Task Prices_only_the_catalog_hits_the_matcher_accepts()
    {
        var stub = new Stub(path => path.Contains("/catalog/") ? (200, Catalog) : path.Contains("/competitivePrice") ? (200, Competitive) : (200, Offers));
        var answer = await Service(stub).LookupAsync("Apple AirPods Pro 2nd Generation", used: true, title => !title.Contains("Case"));

        Assert.Equal(AmazonPriceStatus.Ok, answer.Status);
        Assert.Equal([104.99m, 118.00m, 121.50m], answer.Prices);
        Assert.Equal("B0CHX1W1XY", Assert.Single(answer.Matches).Asin);
        Assert.Contains(stub.Paths, p => p.Contains("keywords=Apple%2CAirPods%2CPro%2C2nd%2CGeneration") && p.Contains("marketplaceIds=ATVPDKIKX0DER"));
        Assert.Contains(stub.Paths, p => p.Contains("/competitivePrice") && p.EndsWith("Asins=B0CHX1W1XY"));   // the rejected case is never priced
        Assert.Contains(stub.Paths, p => p.Contains("/items/B0CHX1W1XY/offers") && p.Contains("ItemCondition=Used"));
    }

    [Fact]
    public async Task Nothing_matching_is_no_matches_and_asks_for_no_prices()
    {
        var stub = new Stub(_ => (200, Catalog));
        var answer = await Service(stub).LookupAsync("Griswold cast iron skillet", used: true, _ => false);
        Assert.Equal(AmazonPriceStatus.NoMatches, answer.Status);
        Assert.Single(stub.Paths);
    }

    [Fact]
    public async Task A_refusal_is_unavailable_never_a_price()
    {
        var answer = await Service(new Stub(_ => (403, """{"errors":[{"code":"Unauthorized"}]}"""))).LookupAsync("anything", false, _ => true);
        Assert.Equal(AmazonPriceStatus.Unavailable, answer.Status);
        Assert.Empty(answer.Prices);
    }

    [Fact]
    public async Task One_pricing_call_failing_still_uses_the_other()
    {
        var stub = new Stub(path => path.Contains("/catalog/") ? (200, Catalog) : path.Contains("/competitivePrice") ? (429, "{}") : (200, Offers));
        var answer = await Service(stub).LookupAsync("Apple AirPods Pro", used: false, title => !title.Contains("Case"));
        Assert.Equal([185.00m], answer.Prices);
    }

    [Theory]
    [InlineData(true, "Atzr|grant", "ATVPDKIKX0DER")]    // the sandbox replays fixed luggage data: never price from it
    [InlineData(false, "", "ATVPDKIKX0DER")]             // no seller grant
    [InlineData(false, "Atzr|grant", "")]                // no marketplace
    public async Task Without_a_production_connection_it_is_unconfigured_and_calls_nothing(bool sandbox, string refresh, string marketplace)
    {
        var stub = new Stub(_ => (200, Catalog));
        var service = Service(stub, sandbox, refresh, marketplace);
        Assert.False(service.Ready);
        Assert.Equal(AmazonPriceStatus.Unconfigured, (await service.LookupAsync("anything", false, _ => true)).Status);
        Assert.Empty(stub.Paths);
    }

    private static AmazonPriceService Service(Stub stub, bool sandbox = false, string refresh = "Atzr|grant", string marketplace = "ATVPDKIKX0DER")
    {
        var options = new AmazonOptions
        {
            ClientId = "amzn1.application-oa2-client.0123456789abcdef0123456789abcdef",
            ClientSecret = "amzn1.oa2-cs.v1." + new string('a', 64),
            RefreshToken = refresh, MarketplaceId = marketplace, SellerId = "A1SELLER", Sandbox = sandbox,
        };
        var log = new ActionLog();
        return new AmazonPriceService(new AmazonService(options, new Factory(stub), log), log);
    }

    private sealed class Stub(Func<string, (int Status, string Body)> answer) : HttpMessageHandler
    {
        public List<string> Paths { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var url = request.RequestUri!.ToString();
            if (url.StartsWith(AmazonEndpoints.LwaTokenUrl, StringComparison.Ordinal))
                return Task.FromResult(Json(200, """{"access_token":"Atza|StubAccessToken","token_type":"bearer","expires_in":3600}"""));
            lock (Paths) Paths.Add(request.RequestUri.PathAndQuery);
            var (status, body) = answer(request.RequestUri.PathAndQuery);
            return Task.FromResult(Json(status, body));
        }

        private static HttpResponseMessage Json(int status, string body) =>
            new((HttpStatusCode)status) { Content = new StringContent(body, Encoding.UTF8, "application/json") };
    }

    private sealed class Factory(Stub handler) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(handler, disposeHandler: false);
    }
}
