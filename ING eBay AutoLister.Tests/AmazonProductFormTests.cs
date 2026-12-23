using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using ING_eBay_AutoLister.Models;
using ING_eBay_AutoLister.Services;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace ING_eBay_AutoLister.Tests;

// A new Amazon product from a phone: the seller answers what the draft cannot, part by part, and the
// form says what is still open. Proven three ways — the mapper on the captured draft and the schema
// fixture, the JSON a phone receives, and the real routes against an Amazon that is a stub.
public class AmazonProductFormTests
{
    private const string Marketplace = "ATVPDKIKX0DER";
    private const string Identifier  = AmazonSellerParts.ProductIdentifier;

    /// <summary>A real, valid UPC-A (the one the mapper tests already use).</summary>
    private const string Upc = "889296112273";

    private static readonly Dictionary<string, string> Declarations = new()
    {
        ["batteries_required"]                 = "false",
        ["supplier_declared_dg_hz_regulation"] = "not_applicable",
    };

    // ── The product identifier: entered by the seller, never made up ─────────────────────────

    [Fact]
    public void A_barcode_the_seller_entered_fills_the_identifier_and_is_recorded_as_theirs()
    {
        var fill = Fill(new()
        {
            [$"{Identifier}.value"] = Upc,
            [$"{Identifier}.type"]  = "UPC",
        });

        var identifier = Attribute(fill, Identifier);
        Assert.Equal(AmazonFillState.Filled, identifier.State);
        Assert.Equal(AmazonListingMapper.SellerAnswerSource, identifier.Source);
        Assert.Equal(Upc, identifier.Payload![0]!["value"]!.GetValue<string>());
        Assert.Equal("upc", identifier.Payload[0]!["type"]!.GetValue<string>());
        Assert.Equal(Marketplace, identifier.Payload[0]!["marketplace_id"]!.GetValue<string>());
        Assert.True(Assert.Single(fill.Choices).Satisfied);
    }

    [Fact]
    public void With_no_barcode_nothing_is_put_in_its_place()
    {
        var fill = Fill(Declarations);

        Assert.Equal(AmazonFillState.MissingConditional, Attribute(fill, Identifier).State);
        Assert.Null(Attribute(fill, Identifier).Payload);
        Assert.False(fill.Payload.ContainsKey(Identifier));
        Assert.False(fill.CanSubmit);

        // The list itself is untouched by this work.
        Assert.Equal(
            ["batteries_included", "batteries_required", "fulfillment_availability", "item_dimensions",
             "item_weight", "merchant_suggested_asin", "number_of_items", "supplier_declared_dg_hz_regulation"],
            AmazonListingMapper.NeverInvent.Keys.Order(StringComparer.Ordinal));
    }

    [Theory]
    [InlineData("889296112274", "upc", "last digit")]      // one digit off
    [InlineData("889296112273", "ean", "13 or 8 digits")]  // right number, wrong kind
    [InlineData("88929611227A", "upc", "digits only")]
    [InlineData("12345", "upc", "12 digits")]
    public void A_number_that_cannot_be_a_real_barcode_is_refused_not_repaired(string number, string kind, string says)
    {
        var fill = Fill(new() { [$"{Identifier}.value"] = number, [$"{Identifier}.type"] = kind });

        var identifier = Attribute(fill, Identifier);
        Assert.Equal(AmazonFillState.InvalidValue, identifier.State);
        Assert.Null(identifier.Payload);
        Assert.Contains(says, identifier.Note, StringComparison.Ordinal);
        Assert.False(fill.CanSubmit);
    }

    [Fact]
    public void A_number_with_no_kind_is_incomplete_and_says_what_is_needed()
    {
        var fill = Fill(new() { [$"{Identifier}.value"] = Upc });

        var identifier = Attribute(fill, Identifier);
        Assert.Equal(AmazonFillState.MissingConditional, identifier.State);
        Assert.Contains("Still needed: Type", identifier.Note, StringComparison.Ordinal);
        Assert.False(fill.CanSubmit);
    }

    [Theory]
    [InlineData("889296112273", true)]
    [InlineData("4006381333931", true)]     // EAN-13
    [InlineData("96385074", true)]          // EAN-8
    [InlineData("195908484728", false)]
    [InlineData("0000000", false)]
    public void The_check_digit_rule_is_GS1s(string digits, bool valid) =>
        Assert.Equal(valid, AmazonSellerParts.HasValidCheckDigit(digits));

    // ── Composites answered part by part ─────────────────────────────────────────────────────

    [Fact]
    public void A_measurement_is_built_against_the_schemas_own_parts_and_units()
    {
        var fill = Fill(new()
        {
            ["item_dimensions.length.value"] = "7.5",
            ["item_dimensions.length.unit"]  = "Inches",
        });

        var dimensions = Attribute(fill, "item_dimensions");
        Assert.Equal(AmazonFillState.Filled, dimensions.State);
        Assert.Equal(AmazonListingMapper.SellerAnswerSource, dimensions.Source);
        Assert.Equal(7.5m, dimensions.Payload![0]!["length"]!["value"]!.GetValue<decimal>());
        Assert.Equal("inches", dimensions.Payload[0]!["length"]!["unit"]!.GetValue<string>());
        Assert.Null(dimensions.Payload[0]!["width"]);
    }

    [Fact]
    public void A_unit_Amazon_does_not_publish_and_a_number_that_is_not_one_are_refused()
    {
        var unit = Attribute(Fill(new()
        {
            ["item_dimensions.length.value"] = "7.5",
            ["item_dimensions.length.unit"]  = "furlongs",
        }), "item_dimensions");
        Assert.Equal(AmazonFillState.InvalidValue, unit.State);
        Assert.Null(unit.Payload);

        var number = Attribute(Fill(new()
        {
            ["item_dimensions.length.value"] = "about seven",
            ["item_dimensions.length.unit"]  = "inches",
        }), "item_dimensions");
        Assert.Equal(AmazonFillState.InvalidValue, number.State);
        Assert.Null(number.Payload);
    }

    [Fact]
    public void Without_the_sellers_answer_the_products_own_size_is_still_never_taken_from_the_box()
    {
        var dimensions = Attribute(Fill([]), "item_dimensions");

        Assert.Null(dimensions.Payload);
        Assert.Equal(AmazonListingMapper.NeverInvent["item_dimensions"], dimensions.Note);
    }

    [Fact]
    public void The_sellers_own_list_price_replaces_the_one_read_off_the_draft()
    {
        var fill = Fill(new() { ["list_price.value"] = "599.00", ["list_price.currency"] = "USD" });

        var price = Attribute(fill, "list_price");
        Assert.Equal(AmazonFillState.Filled, price.State);
        Assert.Equal(599.00m, price.Payload![0]!["value"]!.GetValue<decimal>());
        Assert.Equal(AmazonListingMapper.SellerAnswerSource, price.Source);
    }

    [Fact]
    public void Several_answers_are_one_per_line_where_Amazon_takes_several()
    {
        var fill = Fill(new() { ["supplier_declared_dg_hz_regulation"] = "GHS\nTransportation\n" });

        var payload = Attribute(fill, "supplier_declared_dg_hz_regulation").Payload!.AsArray();
        Assert.Equal(["ghs", "transportation"], payload.Select(e => e!["value"]!.GetValue<string>()));
    }

    [Fact]
    public void An_optional_attribute_can_be_left_off_and_a_required_one_cannot()
    {
        var definition = AmazonListingFillFixtures.SpeakerDefinition();
        var fill = AmazonListingMapper.Map(
            AmazonListingFillFixtures.RealDraft(), definition, Marketplace,
            options: new AmazonFillOptions { Omit = ["color", "brand"] });

        Assert.Equal(AmazonFillState.Empty, Attribute(fill, "color").State);
        Assert.False(fill.Payload.ContainsKey("color"));
        Assert.Equal(AmazonFillState.Filled, Attribute(fill, "brand").State);
    }

    [Fact]
    public void A_required_photo_waits_for_the_next_step_only_when_asked_to()
    {
        var draft = AmazonListingFillFixtures.RealDraft();
        draft.ImageUrls = [];

        AmazonProductTypeDefinition WithPhoto()
        {
            var definition = AmazonListingFillFixtures.SpeakerDefinition();
            definition.Attributes.Add(new AmazonAttribute
            {
                Name = "main_product_image_locator", Title = "Main Image", Required = true,
                RawType = "array", Type = "object", Selectors = ["marketplace_id"],
                Children = [new AmazonAttribute { Name = "media_location", Title = "Location", Type = "string", Required = true }],
            });
            return definition;
        }

        var strict = AmazonListingMapper.Map(draft, WithPhoto(), Marketplace);
        Assert.Equal(AmazonFillState.MissingRequired, Attribute(strict, "main_product_image_locator").State);

        var deferred = AmazonListingMapper.Map(draft, WithPhoto(), Marketplace,
            options: new AmazonFillOptions { DeferPhotos = true });
        var photo = Attribute(deferred, "main_product_image_locator");
        Assert.Equal(AmazonFillState.Deferred, photo.State);
        Assert.False(photo.IsBlocking);
        Assert.Null(photo.Payload);
        Assert.False(deferred.Payload.ContainsKey("main_product_image_locator"));
    }

    [Fact]
    public void The_quantity_the_seller_stated_answers_availability_and_none_is_assumed()
    {
        AmazonProductTypeDefinition WithAvailability()
        {
            var definition = AmazonListingFillFixtures.SpeakerDefinition();
            definition.Attributes.Add(new AmazonAttribute
            {
                Name = "fulfillment_availability", Title = "Fulfillment Availability", Required = true,
                RawType = "array", Type = "object", Selectors = ["fulfillment_channel_code"],
                Children = [new AmazonAttribute { Name = "quantity", Title = "Quantity", Type = "integer" }],
            });
            return definition;
        }

        AmazonListingFill For(int? quantity)
        {
            var request = new AmazonProductSubmitRequest { Draft = Draft(), Quantity = quantity };
            var prepared = AmazonProductForm.Prepare(request);
            return AmazonListingMapper.Map(prepared, WithAvailability(), Marketplace,
                sellerAnswers: prepared.SellerAttributes);
        }

        var stated = Attribute(For(3), "fulfillment_availability");
        Assert.Equal(AmazonFillState.Filled, stated.State);
        Assert.Equal(3, stated.Payload![0]!["quantity"]!.GetValue<int>());

        var unstated = Attribute(For(null), "fulfillment_availability");
        Assert.Equal(AmazonFillState.MissingRequired, unstated.State);
        Assert.Null(unstated.Payload);
    }

    // ── The JSON a phone receives ────────────────────────────────────────────────────────────

    [Fact]
    public void The_form_lists_what_Amazon_needs_with_a_control_a_value_and_a_reason()
    {
        var form = Form(Fill([]));

        Assert.Equal("ok", form.GetProperty("status").GetString());
        Assert.False(form.GetProperty("canSubmit").GetBoolean());
        Assert.Equal("BLUETOOTH_SPEAKER", form.GetProperty("productType").GetString());

        var title = Field(form, "item_name");
        Assert.Equal("text", title.GetProperty("kind").GetString());
        Assert.Equal("yes", title.GetProperty("required").GetString());
        Assert.Equal(180, title.GetProperty("maxLength").GetInt32());
        Assert.True(title.GetProperty("filled").GetBoolean());
        Assert.Contains("Bitaxe", title.GetProperty("value").GetString()!, StringComparison.Ordinal);
        Assert.Equal("the draft title", title.GetProperty("source").GetString());

        var batteries = Field(form, "batteries_required");
        Assert.Equal("yes_no", batteries.GetProperty("kind").GetString());
        Assert.Equal(["true", "false"], Options(batteries));
        Assert.Equal("missing_required", batteries.GetProperty("state").GetString());
        Assert.True(batteries.GetProperty("blocking").GetBoolean());
        Assert.Contains("declaration", batteries.GetProperty("reason").GetString()!, StringComparison.OrdinalIgnoreCase);
        Assert.Equal("", batteries.GetProperty("value").GetString());

        var regulation = Field(form, "supplier_declared_dg_hz_regulation");
        Assert.Equal("multi", regulation.GetProperty("kind").GetString());
        Assert.Equal(5, regulation.GetProperty("maxCount").GetInt32());

        var country = Field(form, "country_of_origin");
        Assert.Equal("pick", country.GetProperty("kind").GetString());
        Assert.Equal("CN", country.GetProperty("value").GetString());
        Assert.Equal("China", country.GetProperty("options")[1].GetProperty("label").GetString());

        Assert.Equal("lines", Field(form, "bullet_point").GetProperty("kind").GetString());
        Assert.Equal("offer", Field(form, "purchasable_offer").GetProperty("step").GetString());
        Assert.Equal("offer", Field(form, "condition_type").GetProperty("step").GetString());
        Assert.Equal("product", title.GetProperty("step").GetString());

        // The identifier is a number and its kind, both still empty, with nothing suggested.
        var identifier = Field(form, Identifier);
        Assert.Equal("product_id", identifier.GetProperty("kind").GetString());
        Assert.Equal("one_of", identifier.GetProperty("required").GetString());
        Assert.Equal(["value", "type"], identifier.GetProperty("parts").EnumerateArray().Select(p => p.GetProperty("key").GetString()));
        Assert.All(identifier.GetProperty("parts").EnumerateArray(), p => Assert.Equal("", p.GetProperty("value").GetString()));
        Assert.Equal(["ean", "gtin", "upc"], Options(identifier.GetProperty("parts")[1]));
        Assert.False(form.GetProperty("productId").GetProperty("filled").GetBoolean());

        // Not the seller's to fill here: an existing ASIN, what Amazon sets itself, and what is optional.
        var names = form.GetProperty("fields").EnumerateArray().Select(f => f.GetProperty("name").GetString()).ToList();
        Assert.DoesNotContain("merchant_suggested_asin", names);
        Assert.DoesNotContain("item_type_keyword", names);
        Assert.DoesNotContain("color", names);

        Assert.Equal(3, form.GetProperty("counts").GetProperty("open").GetInt32());
        Assert.Equal("No photo is going with this product.", form.GetProperty("photos").GetProperty("note").GetString());
        Assert.Equal(0, form.GetProperty("photos").GetProperty("count").GetInt32());

        // Compact: no payload fragments and no optional attributes travel to the phone.
        Assert.False(form.TryGetProperty("payload", out _));
        Assert.False(title.TryGetProperty("payload", out _));
    }

    [Fact]
    public void Once_the_seller_has_answered_the_form_says_ready_and_shows_their_answers_back()
    {
        var answers = new Dictionary<string, string>(Declarations)
        {
            [$"{Identifier}.value"] = Upc,
            [$"{Identifier}.type"]  = "upc",
            ["item_dimensions.length.value"] = "7.5",
            ["item_dimensions.length.unit"]  = "inches",
        };

        var form = Form(Fill(answers));

        Assert.True(form.GetProperty("canSubmit").GetBoolean());
        Assert.Equal(0, form.GetProperty("counts").GetProperty("open").GetInt32());
        Assert.True(form.GetProperty("productId").GetProperty("filled").GetBoolean());

        var identifier = Field(form, Identifier);
        Assert.Equal([Upc, "upc"], identifier.GetProperty("parts").EnumerateArray().Select(p => p.GetProperty("value").GetString()));

        Assert.Equal("false", Field(form, "batteries_required").GetProperty("value").GetString());
        Assert.Equal("you answered it here", Field(form, "batteries_required").GetProperty("source").GetString());

        // An optional attribute the seller answered is shown, so they can see and change it.
        var dimensions = Field(form, "item_dimensions");
        Assert.Equal("group", dimensions.GetProperty("kind").GetString());
        var parts = dimensions.GetProperty("parts").EnumerateArray().ToList();
        Assert.Equal(["length.value", "length.unit", "width.value", "width.unit"], parts.Select(p => p.GetProperty("key").GetString()));
        Assert.Equal(["Length", "Length unit", "Width", "Width unit"], parts.Select(p => p.GetProperty("label").GetString()));
        Assert.Equal(["7.5", "inches", "", ""], parts.Select(p => p.GetProperty("value").GetString()));
        Assert.Equal("number", parts[0].GetProperty("kind").GetString());
        Assert.Equal("pick", parts[1].GetProperty("kind").GetString());
    }

    // ── The routes ───────────────────────────────────────────────────────────────────────────

    [Fact]
    public async Task The_form_route_answers_from_Amazons_schema_and_writes_nothing()
    {
        using var server = await Server.StartAsync(
            AmazonProductTypeFixtures.DefinitionResponse, AmazonProductTypeFixtures.BluetoothSpeakerSchema);

        var form = await server.PostAsync(AmazonProductForm.FormPath, new AmazonProductSubmitRequest
        {
            Draft = Draft(Declarations), Quantity = 2,
        });

        Assert.Equal("ok", form.GetProperty("status").GetString());
        Assert.False(form.GetProperty("canSubmit").GetBoolean());
        Assert.Equal(1, form.GetProperty("counts").GetProperty("open").GetInt32());
        Assert.All(server.Amazon.Requests, r => Assert.Equal(HttpMethod.Get, r.Method));
    }

    [Fact]
    public async Task Without_credentials_the_form_says_so_and_asks_Amazon_nothing()
    {
        using var server = await Server.StartAsync(credentials: false);

        var form = await server.PostAsync(AmazonProductForm.FormPath, new AmazonProductSubmitRequest { Draft = Draft() });

        Assert.Equal(AmazonDefinitionStatus.NotConfigured, form.GetProperty("status").GetString());
        Assert.False(form.GetProperty("canSubmit").GetBoolean());
        Assert.Empty(form.GetProperty("fields").EnumerateArray());
        Assert.Empty(server.Amazon.Requests);
    }

    [Fact]
    public async Task A_new_product_is_submitted_from_the_same_answers_the_form_showed()
    {
        using var server = await Server.StartAsync(
            AmazonProductTypeFixtures.DefinitionResponse, AmazonProductTypeFixtures.BluetoothSpeakerSchema,
            AmazonProductTypeFixtures.DefinitionResponse,
            """{"sku":"ING-NEW-001","status":"ACCEPTED","submissionId":"9c2f","issues":[]}""");

        var answers = new Dictionary<string, string>(Declarations)
        {
            [$"{Identifier}.value"] = Upc,
            [$"{Identifier}.type"]  = "upc",
        };
        AmazonProductSubmitRequest Request() => new() { Draft = Draft(answers), Sku = "ING-NEW-001", Quantity = 2 };

        var form = await server.PostAsync(AmazonProductForm.FormPath, Request());
        Assert.True(form.GetProperty("canSubmit").GetBoolean());

        var answer = await server.PostAsync(AmazonSubmitEndpoints.ProductPath, Request());
        Assert.Equal(AmazonSubmissionState.Submitted, answer.GetProperty("state").GetString());
        Assert.True(answer.GetProperty("awaitingAmazon").GetBoolean());

        var put = Assert.Single(server.Amazon.Requests, r => r.Method == HttpMethod.Put);
        var body = JsonNode.Parse(put.Body)!;
        Assert.Equal("BLUETOOTH_SPEAKER", body["productType"]!.GetValue<string>());
        Assert.Equal("LISTING", body["requirements"]!.GetValue<string>());

        var attributes = body["attributes"]!;
        Assert.Equal(Upc, attributes[Identifier]![0]!["value"]!.GetValue<string>());
        Assert.False(attributes["batteries_required"]![0]!["value"]!.GetValue<bool>());
        Assert.Equal(2, attributes["fulfillment_availability"]![0]!["quantity"]!.GetValue<int>());
        Assert.Equal("DEFAULT", attributes["fulfillment_availability"]![0]!["fulfillment_channel_code"]!.GetValue<string>());
        Assert.Null(attributes["merchant_suggested_asin"]);
        Assert.Null(attributes["main_product_image_locator"]);
    }

    [Fact]
    public async Task A_new_product_with_no_barcode_is_not_sent()
    {
        using var server = await Server.StartAsync(
            AmazonProductTypeFixtures.DefinitionResponse, AmazonProductTypeFixtures.BluetoothSpeakerSchema);

        var answer = await server.PostAsync(AmazonSubmitEndpoints.ProductPath, new AmazonProductSubmitRequest
        {
            Draft = Draft(Declarations), Sku = "ING-NEW-002", Quantity = 1,
        });

        Assert.Equal(AmazonSubmissionState.Blocked, answer.GetProperty("state").GetString());
        Assert.DoesNotContain(server.Amazon.Requests, r => r.Method == HttpMethod.Put);
    }

    [Fact]
    public async Task Product_types_for_a_title_are_Amazons_recommendation_and_none_is_chosen()
    {
        using var server = await Server.StartAsync(AmazonProductTypeFixtures.SearchResponse);

        var answer = await server.GetAsync(AmazonProductForm.TypesPath + "?title=JBL%20Flip%206%20Portable%20Speaker");

        Assert.Equal("ok", answer.GetProperty("status").GetString());
        Assert.Equal("title", answer.GetProperty("searchedBy").GetString());
        Assert.Equal(JsonValueKind.Null, answer.GetProperty("suggested").ValueKind);
        Assert.Equal(["SPEAKERS", "BLUETOOTH_SPEAKER", "HOME_THEATER_SYSTEM"],
            answer.GetProperty("types").EnumerateArray().Select(t => t.GetProperty("name").GetString()));
        Assert.Equal("Bluetooth Speaker", answer.GetProperty("types")[1].GetProperty("displayName").GetString());

        var sent = Assert.Single(server.Amazon.Requests);
        Assert.Contains("itemName=JBL%20Flip%206%20Portable%20Speaker", sent.Url, StringComparison.Ordinal);
        Assert.DoesNotContain("keywords=", sent.Url, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Product_types_for_the_sellers_words_are_a_keyword_search()
    {
        using var server = await Server.StartAsync(AmazonProductTypeFixtures.SearchResponse);

        var answer = await server.GetAsync(AmazonProductForm.TypesPath + "?query=bluetooth%20speaker");

        Assert.Equal("ok", answer.GetProperty("status").GetString());
        Assert.Equal("words", answer.GetProperty("searchedBy").GetString());
        Assert.Equal("BLUETOOTH_SPEAKER", answer.GetProperty("suggested").GetString());

        var sent = Assert.Single(server.Amazon.Requests);
        Assert.Contains("keywords=bluetooth%2Cspeaker", sent.Url, StringComparison.Ordinal);
        Assert.DoesNotContain("itemName=", sent.Url, StringComparison.Ordinal);
    }

    [Fact]
    public async Task No_search_words_asks_Amazon_nothing()
    {
        using var server = await Server.StartAsync();

        var answer = await server.GetAsync(AmazonProductForm.TypesPath);

        Assert.Equal(AmazonDefinitionStatus.NoMatch, answer.GetProperty("status").GetString());
        Assert.Empty(answer.GetProperty("types").EnumerateArray());
        Assert.Empty(server.Amazon.Requests);
    }

    // ── Helpers ──────────────────────────────────────────────────────────────────────────────

    private static AmazonFillRequest Draft(Dictionary<string, string>? answers = null)
    {
        var json = JsonSerializer.Serialize(AmazonListingFillFixtures.RealDraft());
        var draft = JsonSerializer.Deserialize<AmazonFillRequest>(json)!;
        draft.ProductType = "BLUETOOTH_SPEAKER";
        draft.ImageUrls = [];
        draft.SellerAttributes = new Dictionary<string, string>(answers ?? []);
        return draft;
    }

    private static AmazonListingFill Fill(Dictionary<string, string> answers) =>
        AmazonListingMapper.Map(
            AmazonListingFillFixtures.RealDraft(), AmazonListingFillFixtures.SpeakerDefinition(), Marketplace,
            sellerAnswers: answers, options: new AmazonFillOptions { DeferPhotos = true });

    private static AmazonFilledAttribute Attribute(AmazonListingFill fill, string name) =>
        fill.Attributes.Single(a => a.Name == name);

    /// <summary>The form exactly as the route serialises it.</summary>
    private static JsonElement Form(AmazonListingFill fill) =>
        JsonSerializer.SerializeToElement(AmazonProductForm.Describe(fill), JsonSerializerOptions.Web);

    private static JsonElement Field(JsonElement form, string name) =>
        form.GetProperty("fields").EnumerateArray().Single(f => f.GetProperty("name").GetString() == name);

    private static IEnumerable<string?> Options(JsonElement field) =>
        field.GetProperty("options").EnumerateArray().Select(o => o.GetProperty("value").GetString());

    private sealed record Sent(HttpMethod Method, string Url, string Body);

    private sealed class StubAmazon(IEnumerable<string> answers) : HttpMessageHandler
    {
        private readonly Queue<string> _answers = new(answers);

        public List<Sent> Requests { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var url = request.RequestUri!.AbsoluteUri;
            if (url.StartsWith(AmazonEndpoints.LwaTokenUrl, StringComparison.Ordinal))
                return Json("""{"access_token":"Atza|StubAccessToken","token_type":"bearer","expires_in":3600}""");

            var body = request.Content is null ? "" : await request.Content.ReadAsStringAsync(cancellationToken);
            Requests.Add(new Sent(request.Method, url, body));
            return Json(_answers.Count > 0 ? _answers.Dequeue() : "{}");
        }

        private static HttpResponseMessage Json(string body) =>
            new(HttpStatusCode.OK) { Content = new StringContent(body, Encoding.UTF8, "application/json") };
    }

    private sealed class StubFactory(StubAmazon handler) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(handler, disposeHandler: false);
    }

    private sealed class Server : IDisposable
    {
        private readonly WebApplication _app;
        private readonly HttpClient _client;
        private readonly string _root;

        private Server(WebApplication app, HttpClient client, string root, StubAmazon amazon)
        {
            _app = app; _client = client; _root = root; Amazon = amazon;
        }

        public StubAmazon Amazon { get; }

        public static Task<Server> StartAsync(params string[] answers) => StartAsync(true, answers);

        public static Task<Server> StartAsync(bool credentials) => StartAsync(credentials, []);

        private static async Task<Server> StartAsync(bool credentials, string[] answers)
        {
            var root = Path.Combine(Path.GetTempPath(), "amazon-form-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(root);

            var settings = new Dictionary<string, string?>();
            if (credentials)
            {
                settings["Credentials:AmazonClientId"]      = "amzn1.application-oa2-client.stub";
                settings["Credentials:AmazonClientSecret"]  = "amzn1.oa2-cs.v1.NotARealSecret";
                settings["Credentials:AmazonRefreshToken"]  = "Atzr|NotARealRefreshToken";
                settings["Credentials:AmazonMarketplaceId"] = Marketplace;
                settings["Credentials:AmazonSellerId"]      = "A1SELLERTOKEN";
            }

            var builder = WebApplication.CreateBuilder(new WebApplicationOptions
            {
                ContentRootPath = root,
                EnvironmentName = "Production",
            });
            builder.Logging.ClearProviders();
            builder.WebHost.UseUrls("http://127.0.0.1:0");
            builder.Configuration.AddInMemoryCollection(settings);

            var amazon = new StubAmazon(answers);
            builder.Services.AddSingleton<IHttpClientFactory>(new StubFactory(amazon));
            builder.Services.AddSingleton<ActionLog>();
            builder.Services.AddSingleton(AmazonOptions.FromConfiguration(builder.Configuration));
            builder.Services.AddSingleton<AmazonService>();
            builder.Services.AddSingleton(new AmazonSchemaCache(Path.Combine(root, "schemas")));
            builder.Services.AddSingleton<AmazonProductTypeService>();
            builder.Services.AddSingleton<AmazonListingSubmitService>();

            var app = builder.Build();
            AmazonProductForm.Map(app);
            AmazonSubmitEndpoints.Map(app);
            await app.StartAsync();

            var address = app.Services.GetRequiredService<IServer>()
                .Features.Get<IServerAddressesFeature>()!.Addresses.First();

            return new Server(app, new HttpClient { BaseAddress = new Uri(address) }, root, amazon);
        }

        public async Task<JsonElement> PostAsync<T>(string path, T request)
        {
            var response = await _client.PostAsJsonAsync(path, request);
            Assert.True(response.IsSuccessStatusCode, $"HTTP {(int)response.StatusCode}");
            return JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement.Clone();
        }

        public async Task<JsonElement> GetAsync(string path)
        {
            var response = await _client.GetAsync(path);
            Assert.True(response.IsSuccessStatusCode, $"HTTP {(int)response.StatusCode}");
            return JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement.Clone();
        }

        public void Dispose()
        {
            _client.Dispose();
            _app.StopAsync().GetAwaiter().GetResult();
            ((IDisposable)_app).Dispose();
            try { Directory.Delete(_root, recursive: true); } catch (IOException) { }
        }
    }
}
