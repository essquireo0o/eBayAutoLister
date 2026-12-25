using System.Net;
using System.Text;
using System.Text.Json;
using ING_eBay_AutoLister.Services;

namespace ING_eBay_AutoLister.Tests;

/// <summary>
/// <c>GET /api/amazon/catalog</c>: the products an offer could attach to, read from Amazon's Catalog
/// Items API 2022-04-01. Amazon is stood in for at the HTTP layer; nothing here reaches it.
/// </summary>
public class AmazonCatalogSearchTests
{
    /// <summary>
    /// A searchCatalogItems answer in Amazon's documented shape for
    /// <c>includedData=summaries,images,productTypes</c>: each of the three is an array with one entry
    /// per marketplace.
    /// </summary>
    private const string Sample = """
        {
          "numberOfResults": 3,
          "pagination": { "nextToken": "xsdflkj324lkjsdlkj3423klkjsdfkljlk2j34klj2l3k4jlksdjl234" },
          "refinements": {
            "brands": [ { "numberOfResults": 2, "brandName": "Sony" } ],
            "classifications": [ { "numberOfResults": 3, "displayName": "Electronics", "classificationId": "172282" } ]
          },
          "items": [
            {
              "asin": "B0863TXGM3",
              "images": [
                {
                  "marketplaceId": "ATVPDKIKX0DER",
                  "images": [
                    { "variant": "PT01", "link": "https://m.media-amazon.com/images/I/51aXvjzcukL.jpg", "height": 500, "width": 500 },
                    { "variant": "MAIN", "link": "https://m.media-amazon.com/images/I/71o8Q5XJS5L.jpg", "height": 2560, "width": 2560 }
                  ]
                }
              ],
              "productTypes": [ { "marketplaceId": "ATVPDKIKX0DER", "productType": "HEADPHONES" } ],
              "summaries": [
                {
                  "marketplaceId": "ATVPDKIKX0DER",
                  "brand": "Sony",
                  "browseClassification": { "displayName": "Over-Ear Headphones", "classificationId": "12097479011" },
                  "color": "Black",
                  "itemClassification": "BASE_PRODUCT",
                  "itemName": "Sony WH-1000XM4 Wireless Premium Noise Canceling Overhead Headphones, Black",
                  "manufacturer": "Sony",
                  "modelNumber": "WH1000XM4/B",
                  "packageQuantity": 1,
                  "partNumber": "WH1000XM4/B",
                  "websiteDisplayGroup": "wireless_display_on_website",
                  "websiteDisplayGroupName": "Wireless"
                }
              ]
            },
            {
              "asin": "B08MVGF24M",
              "images": [ { "marketplaceId": "ATVPDKIKX0DER", "images": [] } ],
              "productTypes": [],
              "summaries": [
                { "marketplaceId": "A2EUQ1WTGCTBG2", "brand": "Sony CA", "itemName": "Casque Sony WH-1000XM4" },
                { "marketplaceId": "ATVPDKIKX0DER", "itemName": "Sony WH-1000XM4 Headphones, Silver (Renewed)" }
              ]
            },
            {
              "asin": "B09XS7JWHH",
              "summaries": [ { "marketplaceId": "ATVPDKIKX0DER", "brand": "Sony" } ]
            },
            {
              "images": [],
              "summaries": [ { "marketplaceId": "ATVPDKIKX0DER", "itemName": "A product with no ASIN" } ]
            }
          ]
        }
        """;

    // ── Reading Amazon's answer ──────────────────────────────────────────────────────────────

    [Fact]
    public void A_product_comes_back_with_its_title_brand_main_image_and_product_type()
    {
        var first = AmazonCatalogParser.Items(Sample, "ATVPDKIKX0DER")[0];

        Assert.Equal("B0863TXGM3", first.Asin);
        Assert.Equal("Sony WH-1000XM4 Wireless Premium Noise Canceling Overhead Headphones, Black", first.Title);
        Assert.Equal("Sony", first.Brand);
        Assert.Equal("HEADPHONES", first.ProductType);

        // MAIN, not whichever image Amazon happened to list first.
        Assert.Equal("https://m.media-amazon.com/images/I/71o8Q5XJS5L.jpg", first.ImageUrl);
    }

    [Fact]
    public void The_marketplace_that_was_asked_about_is_the_one_that_is_read()
    {
        var second = AmazonCatalogParser.Items(Sample, "ATVPDKIKX0DER")[1];

        // The Canadian summary is listed first. Reading it would title a US offer in French.
        Assert.Equal("Sony WH-1000XM4 Headphones, Silver (Renewed)", second.Title);

        // What Amazon did not say stays unsaid: no brand, no image, no product type are invented.
        Assert.Equal("", second.Brand);
        Assert.Equal("", second.ImageUrl);
        Assert.Equal("", second.ProductType);
    }

    [Fact]
    public void A_product_with_no_ASIN_or_no_title_is_left_out()
    {
        var items = AmazonCatalogParser.Items(Sample, "ATVPDKIKX0DER");

        Assert.Equal(["B0863TXGM3", "B08MVGF24M"], items.Select(i => i.Asin));
    }

    [Fact]
    public void Never_more_than_ten()
    {
        var many = "{\"items\":[" + string.Join(",", Enumerable.Range(0, 25).Select(i =>
            $$"""{"asin":"B0000000{{i:00}}","summaries":[{"marketplaceId":"ATVPDKIKX0DER","itemName":"Item {{i}}"}]}""")) + "]}";

        Assert.Equal(10, AmazonCatalogParser.Items(many, "ATVPDKIKX0DER").Count);
    }

    [Theory]
    [InlineData("{}")]
    [InlineData("""{"items":null}""")]
    [InlineData("""{"items":[]}""")]
    [InlineData("[]")]
    public void An_answer_with_no_items_is_no_matches(string json)
    {
        Assert.Empty(AmazonCatalogParser.Items(json, "ATVPDKIKX0DER"));
    }

    // ── Asking ───────────────────────────────────────────────────────────────────────────────

    [Theory]
    [InlineData("027242919419", "027242919419", "UPC")]
    [InlineData("0 27242-91941 9", "027242919419", "UPC")]
    [InlineData("4548736112117", "4548736112117", "EAN")]
    [InlineData("9780306406157", "9780306406157", "EAN")]
    [InlineData("96385074", "96385074", "EAN")]
    [InlineData("10027242919416", "10027242919416", "GTIN")]
    public void A_barcode_is_named_by_its_length(string typed, string digits, string type)
    {
        Assert.Equal((digits, type), AmazonCatalogParser.Barcode(typed));
    }

    [Theory]
    [InlineData("")]
    [InlineData("12345")]
    [InlineData("02724291941")]      // eleven digits: one short of a UPC, and not padded into one
    [InlineData("B0863TXGM3")]
    [InlineData("02724291941X")]
    public void Anything_else_is_not_a_barcode_and_is_not_made_into_one(string typed)
    {
        Assert.Null(AmazonCatalogParser.Barcode(typed));
    }

    [Fact]
    public void A_word_search_asks_for_summaries_images_and_product_types()
    {
        var path = AmazonCatalogParser.KeywordPath("ATVPDKIKX0DER", AmazonCatalogParser.Keywords("Sony  WH-1000XM4, black"));

        Assert.Equal(
            "/catalog/2022-04-01/items?marketplaceIds=ATVPDKIKX0DER&keywords=Sony%2CWH-1000XM4%2Cblack" +
            "&includedData=summaries,images,productTypes&pageSize=10", path);
    }

    [Fact]
    public void A_barcode_search_uses_identifiers_and_never_keywords()
    {
        var path = AmazonCatalogParser.IdentifierPath("ATVPDKIKX0DER", "027242919419", "UPC");

        Assert.Equal(
            "/catalog/2022-04-01/items?marketplaceIds=ATVPDKIKX0DER&identifiers=027242919419&identifiersType=UPC" +
            "&includedData=summaries,images,productTypes&pageSize=10", path);

        // Amazon refuses a request that carries both.
        Assert.DoesNotContain("keywords", path, StringComparison.Ordinal);
    }

    // ── The service, against an Amazon that is not Amazon ────────────────────────────────────

    [Fact]
    public async Task A_search_by_words_returns_the_products()
    {
        var amazon = new StubAmazon((200, Sample));

        var answer = await Service(amazon).SearchAsync("sony wh-1000xm4", upc: null);

        Assert.Equal("ok", answer.Status);
        Assert.Equal("query", answer.SearchedBy);
        Assert.Equal(2, answer.Matches.Count);

        var sent = Assert.Single(amazon.Requests);
        Assert.Equal(HttpMethod.Get, sent.Method);
        Assert.StartsWith("https://sellingpartnerapi-na.amazon.com/catalog/2022-04-01/items?", sent.Url, StringComparison.Ordinal);
        Assert.Contains("keywords=sony%2Cwh-1000xm4", sent.Url, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_barcode_is_searched_first_and_words_are_not_needed_when_it_matches()
    {
        var amazon = new StubAmazon((200, Sample));

        var answer = await Service(amazon).SearchAsync("sony headphones", upc: "027242919419");

        Assert.Equal("ok", answer.Status);
        Assert.Equal("upc", answer.SearchedBy);
        Assert.Contains("identifiersType=UPC", Assert.Single(amazon.Requests).Url, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_barcode_Amazon_does_not_know_falls_back_to_the_words()
    {
        var amazon = new StubAmazon((200, """{"numberOfResults":0,"items":[]}"""), (200, Sample));

        var answer = await Service(amazon).SearchAsync("sony headphones", upc: "027242919419");

        Assert.Equal("ok", answer.Status);
        Assert.Equal("query", answer.SearchedBy);
        Assert.Equal(2, amazon.Requests.Count);
    }

    [Fact]
    public async Task Nothing_found_is_none_and_says_so()
    {
        var amazon = new StubAmazon((200, """{"numberOfResults":0,"items":[]}"""));

        var answer = await Service(amazon).SearchAsync("zzzz no such thing", upc: null);

        Assert.Equal("none", answer.Status);
        Assert.Empty(answer.Matches);
        Assert.NotEqual("", answer.Detail);
    }

    [Fact]
    public async Task Being_throttled_is_unavailable_and_is_not_retried()
    {
        // A second answer is queued so that a retry, if there were one, would succeed and hide itself.
        var amazon = new StubAmazon(
            (429, """{"errors":[{"code":"QuotaExceeded","message":"You exceeded your quota for the requested resource.","details":""}]}"""),
            (200, Sample));

        var answer = await Service(amazon).SearchAsync("sony wh-1000xm4", upc: "027242919419");

        Assert.Equal("unavailable", answer.Status);
        Assert.Empty(answer.Matches);
        Assert.Contains("Wait a few seconds", answer.Detail, StringComparison.Ordinal);
        Assert.Single(amazon.Requests);
    }

    [Fact]
    public async Task A_refusal_is_unavailable_and_does_not_quote_Amazons_body()
    {
        var amazon = new StubAmazon((403, """{"errors":[{"code":"Unauthorized","message":"Access to requested resource is denied.","details":"SECRET-DETAIL"}]}"""));

        var answer = await Service(amazon).SearchAsync("sony", upc: null);

        Assert.Equal("unavailable", answer.Status);
        Assert.Contains("403", answer.Detail, StringComparison.Ordinal);
        Assert.DoesNotContain("SECRET-DETAIL", answer.Detail, StringComparison.Ordinal);
    }

    [Fact]
    public async Task The_sandbox_is_not_a_catalogue_and_nothing_is_asked_of_it()
    {
        var amazon = new StubAmazon((200, Sample));

        var answer = await Service(amazon, sandbox: true).SearchAsync("sony", upc: null);

        Assert.Equal("not_configured", answer.Status);
        Assert.Empty(amazon.Requests);
    }

    [Fact]
    public async Task Without_credentials_nothing_is_asked()
    {
        var amazon = new StubAmazon((200, Sample));
        var service = new AmazonCatalogService(
            new AmazonService(new AmazonOptions { Sandbox = false }, new StubFactory(amazon), new ActionLog()), new ActionLog());

        var answer = await service.SearchAsync("sony", upc: null);

        Assert.Equal("not_configured", answer.Status);
        Assert.Empty(amazon.Requests);
    }

    [Theory]
    [InlineData(null, null)]
    [InlineData("   ", "")]
    [InlineData("", "not-a-barcode")]
    public async Task Nothing_to_search_for_is_none_without_a_request(string? query, string? upc)
    {
        var amazon = new StubAmazon((200, Sample));

        var answer = await Service(amazon).SearchAsync(query, upc);

        Assert.Equal("none", answer.Status);
        Assert.Empty(amazon.Requests);
    }

    [Fact]
    public async Task The_answer_is_the_shape_the_app_was_promised_and_carries_no_credential()
    {
        var amazon = new StubAmazon((200, Sample));
        var answer = await Service(amazon).SearchAsync("sony wh-1000xm4", upc: null);

        var raw  = JsonSerializer.Serialize(AmazonCatalogEndpoints.Describe(answer));
        var json = JsonDocument.Parse(raw).RootElement;

        Assert.Equal("ok", json.GetProperty("status").GetString());
        Assert.Equal(JsonValueKind.String, json.GetProperty("detail").ValueKind);

        var match = json.GetProperty("matches")[0];
        Assert.Equal(
            ["asin", "title", "brand", "imageUrl", "productType"],
            match.EnumerateObject().Select(p => p.Name));

        foreach (var secret in new[] { "NotARealSecret", "NotARealRefreshToken", "StubAccessToken", "A1SELLERTOKEN" })
            Assert.DoesNotContain(secret, raw, StringComparison.Ordinal);
    }

    // ── Stand-ins ────────────────────────────────────────────────────────────────────────────

    private static AmazonCatalogService Service(StubAmazon amazon, bool sandbox = false)
    {
        var options = new AmazonOptions
        {
            ClientId = "amzn1.application-oa2-client.stub", ClientSecret = "amzn1.oa2-cs.v1.NotARealSecret",
            RefreshToken = "Atzr|NotARealRefreshToken", MarketplaceId = "ATVPDKIKX0DER", SellerId = "A1SELLERTOKEN",
            Sandbox = sandbox,
        };
        var log = new ActionLog();
        return new AmazonCatalogService(new AmazonService(options, new StubFactory(amazon), log), log);
    }

    private sealed record Sent(HttpMethod Method, string Url);

    private sealed class StubAmazon(params (int Status, string Body)[] answers) : HttpMessageHandler
    {
        private readonly Queue<(int Status, string Body)> _answers = new(answers);

        public List<Sent> Requests { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var url = request.RequestUri!.AbsoluteUri;

            if (url.StartsWith(AmazonEndpoints.LwaTokenUrl, StringComparison.Ordinal))
                return Task.FromResult(Json(200, """{"access_token":"Atza|StubAccessToken","token_type":"bearer","expires_in":3600}"""));

            // The catalogue search is a read. Anything else arriving here is a bug worth failing on.
            Assert.Equal(HttpMethod.Get, request.Method);

            Requests.Add(new Sent(request.Method, url));
            var (status, body) = _answers.Count > 0 ? _answers.Dequeue() : (500, "{}");
            return Task.FromResult(Json(status, body));
        }

        private static HttpResponseMessage Json(int status, string body) =>
            new((HttpStatusCode)status) { Content = new StringContent(body, Encoding.UTF8, "application/json") };
    }

    private sealed class StubFactory(StubAmazon handler) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(handler, disposeHandler: false);
    }
}
