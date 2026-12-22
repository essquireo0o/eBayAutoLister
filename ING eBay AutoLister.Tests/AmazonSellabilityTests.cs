using System.Net;
using System.Text;
using System.Text.Json;
using ING_eBay_AutoLister.Services;

namespace ING_eBay_AutoLister.Tests;

/// <summary>
/// <c>GET /api/amazon/restrictions</c> (Listings Restrictions 2021-08-01) and <c>GET /api/amazon/fees</c>
/// (Product Fees v0, getMyFeesEstimateForASIN). Amazon is stood in for at the HTTP layer; nothing here
/// reaches it. The owner gate on the two routes is proven in <see cref="AmazonOwnerGateTests"/>.
/// </summary>
public class AmazonSellabilityTests
{
    /// <summary>The 200 example from Amazon's published model for getListingsRestrictions, as published (no reasonCode).</summary>
    private const string RestrictedExample = """
        {
          "restrictions": [
            {
              "marketplaceId": "ATVPDKIKX0DER",
              "conditionType": "used_acceptable",
              "reasons": [
                {
                  "message": "You cannot list the product in this condition.",
                  "links": [
                    {
                      "resource": "https://sellercentral.amazon.com/hz/approvalrequest/restrictions/approve?asin=B0000ASIN1",
                      "verb": "GET",
                      "title": "Request Approval via Seller Central.",
                      "type": "text/html"
                    }
                  ]
                }
              ]
            }
          ]
        }
        """;

    /// <summary>The same schema with every field the model defines, across two conditions and a second marketplace.</summary>
    private const string RestrictedFull = """
        {
          "restrictions": [
            {
              "marketplaceId": "ATVPDKIKX0DER",
              "conditionType": "new_new",
              "reasons": [
                {
                  "message": "You need approval to list in this brand.",
                  "reasonCode": "APPROVAL_REQUIRED",
                  "links": [
                    { "resource": "https://sellercentral.amazon.com/hz/approvalrequest/restrictions/approve?asin=B0863TXGM3", "verb": "GET", "title": "Request Approval via Seller Central.", "type": "text/html" }
                  ]
                }
              ]
            },
            {
              "marketplaceId": "ATVPDKIKX0DER",
              "conditionType": "used_good",
              "reasons": [ { "message": "You are not eligible to list this product.", "reasonCode": "NOT_ELIGIBLE" } ]
            },
            {
              "marketplaceId": "A2EUQ1WTGCTBG2",
              "conditionType": "new_new",
              "reasons": [ { "message": "Not for this marketplace.", "reasonCode": "NOT_ELIGIBLE" } ]
            }
          ]
        }
        """;

    private const string Unrestricted = """{ "restrictions": [] }""";

    /// <summary>
    /// A getMyFeesEstimateForASIN answer in the published schema for a merchant-fulfilled offer at
    /// 100.00: the envelope is the model's own example, with a fee breakdown filled in.
    /// </summary>
    private const string FeesSample = """
        {
          "payload": {
            "FeesEstimateResult": {
              "Status": "Success",
              "FeesEstimateIdentifier": {
                "MarketplaceId": "ATVPDKIKX0DER",
                "IdType": "ASIN",
                "SellerId": "AXXXXXXXXXXXXX",
                "SellerInputIdentifier": "ING-B0863TXGM3",
                "IsAmazonFulfilled": false,
                "IdValue": "B0863TXGM3",
                "PriceToEstimateFees": {
                  "ListingPrice": { "CurrencyCode": "USD", "Amount": 100.00 },
                  "Shipping": { "CurrencyCode": "USD", "Amount": 0 }
                }
              },
              "FeesEstimate": {
                "TimeOfFeesEstimation": "2026-12-22T21:15:02.000Z",
                "TotalFeesEstimate": { "CurrencyCode": "USD", "Amount": 9.80 },
                "FeeDetailList": [
                  {
                    "FeeType": "ReferralFee",
                    "FeeAmount": { "CurrencyCode": "USD", "Amount": 8.50 },
                    "FeePromotion": { "CurrencyCode": "USD", "Amount": 0.50 },
                    "FinalFee": { "CurrencyCode": "USD", "Amount": 8.00 }
                  },
                  {
                    "FeeType": "VariableClosingFee",
                    "FeeAmount": { "CurrencyCode": "USD", "Amount": 1.80 },
                    "FinalFee": { "CurrencyCode": "USD", "Amount": 1.80 }
                  },
                  {
                    "FeeType": "PerItemFee",
                    "FeeAmount": { "CurrencyCode": "USD", "Amount": 0 },
                    "FinalFee": { "CurrencyCode": "USD", "Amount": 0 }
                  }
                ]
              }
            }
          }
        }
        """;

    /// <summary>The 200 example from Amazon's published model, as published: a total and an empty breakdown.</summary>
    private const string FeesModelExample = """
        {
          "payload": {
            "FeesEstimateResult": {
              "Status": "Success",
              "FeesEstimateIdentifier": {
                "MarketplaceId": "ATVPDKIKX0DER", "IdType": "ASIN", "SellerId": "AXXXXXXXXXXXXX",
                "SellerInputIdentifier": "UmaS1", "IsAmazonFulfilled": false, "IdValue": "B00V5DG6IQ",
                "PriceToEstimateFees": {
                  "ListingPrice": { "CurrencyCode": "USD", "Amount": 10 },
                  "Shipping": { "CurrencyCode": "USD", "Amount": 10 },
                  "Points": { "PointsNumber": 0, "PointsMonetaryValue": { "CurrencyCode": "USD", "Amount": 0 } }
                }
              },
              "FeesEstimate": {
                "TimeOfFeesEstimation": "Mon Oct 28 18:49:32 UTC 2019",
                "TotalFeesEstimate": { "CurrencyCode": "USD", "Amount": 3.0 },
                "FeeDetailList": []
              },
              "Error": { "Type": "", "Code": "", "Message": "", "Detail": [] }
            }
          }
        }
        """;

    private const string FeesClientError = """
        {
          "payload": {
            "FeesEstimateResult": {
              "Status": "ClientError",
              "FeesEstimateIdentifier": { "MarketplaceId": "ATVPDKIKX0DER", "IdType": "ASIN", "IdValue": "B0863TXGM3", "IsAmazonFulfilled": false },
              "Error": { "Type": "Sender", "Code": "InvalidParameterValue", "Message": "There is an client-side error. Please verify your inputs.", "Detail": [] }
            }
          }
        }
        """;

    // ── Reading restrictions ─────────────────────────────────────────────────────────────────

    [Fact]
    public void Amazons_own_example_is_read_with_its_reason_and_approval_link_unchanged()
    {
        var restriction = Assert.Single(AmazonRestrictionsParser.Restrictions(RestrictedExample, "ATVPDKIKX0DER")!);

        Assert.Equal("used_acceptable", restriction.ConditionType);
        var reason = Assert.Single(restriction.Reasons);
        Assert.Equal("You cannot list the product in this condition.", reason.Message);
        Assert.Equal("", reason.ReasonCode);

        var link = Assert.Single(reason.Links);
        Assert.Equal("https://sellercentral.amazon.com/hz/approvalrequest/restrictions/approve?asin=B0000ASIN1", link.Resource);
        Assert.Equal("GET", link.Verb);
        Assert.Equal("Request Approval via Seller Central.", link.Title);
        Assert.Equal("text/html", link.Type);
    }

    [Fact]
    public void Only_the_marketplace_and_the_condition_asked_about_are_kept()
    {
        var all = AmazonRestrictionsParser.Restrictions(RestrictedFull, "ATVPDKIKX0DER")!;
        Assert.Equal(["new_new", "used_good"], all.Select(r => r.ConditionType));

        var used = Assert.Single(AmazonRestrictionsParser.Restrictions(RestrictedFull, "ATVPDKIKX0DER", "used_good")!);
        Assert.Equal("NOT_ELIGIBLE", Assert.Single(used.Reasons).ReasonCode);
        Assert.Empty(used.Reasons[0].Links);

        Assert.Empty(AmazonRestrictionsParser.Restrictions(RestrictedFull, "ATVPDKIKX0DER", "used_like_new")!);
    }

    [Fact]
    public void An_empty_list_is_no_restrictions_and_a_body_without_the_list_is_no_answer()
    {
        Assert.Empty(AmazonRestrictionsParser.Restrictions(Unrestricted)!);

        Assert.Null(AmazonRestrictionsParser.Restrictions("{}"));
        Assert.Null(AmazonRestrictionsParser.Restrictions("""{"restrictions":null}"""));
        Assert.Null(AmazonRestrictionsParser.Restrictions("""[{"code":"BAD_REQUEST","message":"Invalid 'asin' provided."}]"""));
    }

    [Fact]
    public void The_request_names_the_asin_the_seller_the_marketplace_and_the_condition()
    {
        Assert.Equal(
            "/listings/2021-08-01/restrictions?asin=B0863TXGM3&sellerId=A1SELLERTOKEN&marketplaceIds=ATVPDKIKX0DER" +
            "&conditionType=used_good&reasonLocale=en_US",
            AmazonRestrictionsParser.Path("B0863TXGM3", "A1SELLERTOKEN", "ATVPDKIKX0DER", "used_good"));

        Assert.DoesNotContain("conditionType", AmazonRestrictionsParser.Path("B0863TXGM3", "A1SELLERTOKEN", "ATVPDKIKX0DER", ""));
    }

    // ── Asking about restrictions ────────────────────────────────────────────────────────────

    [Fact]
    public async Task No_restrictions_is_allowed_and_it_took_one_read()
    {
        var amazon = new StubAmazon((200, Unrestricted));
        var answer = await Service(amazon).RestrictionsAsync(" b0863txgm3 ", "used_good");

        Assert.Equal("ok", answer.Status);
        Assert.True(answer.Allowed);
        Assert.Empty(answer.Restrictions);
        Assert.Equal("B0863TXGM3", answer.Asin);

        var sent = Assert.Single(amazon.Requests);
        Assert.Equal(HttpMethod.Get, sent.Method);
        Assert.Contains("/listings/2021-08-01/restrictions?asin=B0863TXGM3&sellerId=A1SELLERTOKEN&marketplaceIds=ATVPDKIKX0DER&conditionType=used_good", sent.Url);
    }

    [Fact]
    public async Task A_restriction_is_not_allowed_and_carries_Amazons_reasons()
    {
        var answer = await Service(new StubAmazon((200, RestrictedFull))).RestrictionsAsync("B0863TXGM3", "new_new");

        Assert.Equal("ok", answer.Status);
        Assert.False(answer.Allowed);
        var reason = Assert.Single(Assert.Single(answer.Restrictions).Reasons);
        Assert.Equal("You need approval to list in this brand.", reason.Message);
        Assert.Equal("APPROVAL_REQUIRED", reason.ReasonCode);
        Assert.StartsWith("https://sellercentral.amazon.com/", Assert.Single(reason.Links).Resource);
    }

    [Theory]
    [InlineData(429)]
    [InlineData(403)]
    [InlineData(500)]
    public async Task A_refusal_or_a_throttle_is_unavailable_never_allowed_and_never_retried(int status)
    {
        var amazon = new StubAmazon((status, """[{"code":"QuotaExceeded","message":"You exceeded your quota for the requested resource."}]"""), (200, Unrestricted));
        var answer = await Service(amazon).RestrictionsAsync("B0863TXGM3", "new_new");

        Assert.Equal("unavailable", answer.Status);
        Assert.Null(answer.Allowed);
        Assert.Single(amazon.Requests);
    }

    [Fact]
    public async Task An_unreadable_answer_is_unavailable_not_allowed()
    {
        foreach (var body in new[] { "{}", "<html>gateway</html>" })
        {
            var answer = await Service(new StubAmazon((200, body))).RestrictionsAsync("B0863TXGM3", "new_new");
            Assert.Equal("unavailable", answer.Status);
            Assert.Null(answer.Allowed);
        }
    }

    [Theory]
    [InlineData("", "new_new")]
    [InlineData("B0863TXGM", "new_new")]
    [InlineData("B0863TXGM3!", "new_new")]
    [InlineData("B0863TXGM3", "used_god")]
    [InlineData("B0863TXGM3", "New")]
    public async Task A_bad_asin_or_an_unknown_condition_is_refused_before_Amazon_is_asked(string asin, string condition)
    {
        var amazon = new StubAmazon((200, Unrestricted));
        var answer = await Service(amazon).RestrictionsAsync(asin, condition);

        Assert.Equal("bad_request", answer.Status);
        Assert.Null(answer.Allowed);
        Assert.Empty(amazon.Requests);
    }

    [Fact]
    public async Task The_sandbox_and_a_missing_seller_id_are_not_configured_and_ask_nothing()
    {
        var amazon = new StubAmazon((200, Unrestricted));

        Assert.Equal("not_configured", (await Service(amazon, sandbox: true).RestrictionsAsync("B0863TXGM3", "new_new")).Status);
        Assert.Equal("not_configured", (await Service(amazon, sellerId: "").RestrictionsAsync("B0863TXGM3", "new_new")).Status);
        Assert.Equal("not_configured", (await Service(amazon, sandbox: true).FeesAsync("B0863TXGM3", "24.99")).Status);
        Assert.Empty(amazon.Requests);
    }

    // ── Reading fees ─────────────────────────────────────────────────────────────────────────

    [Fact]
    public void The_breakdown_is_read_at_each_final_fee_with_Amazons_total()
    {
        var estimate = AmazonFeesParser.Estimate(FeesSample)!;

        Assert.True(estimate.Succeeded);
        Assert.Equal(9.80m, estimate.TotalFees);
        Assert.Equal("USD", estimate.Currency);
        Assert.Equal(8.00m, estimate.ReferralFee);   // FinalFee, after the promotion — not FeeAmount.
        Assert.Equal(
            [("ReferralFee", 8.00m), ("VariableClosingFee", 1.80m), ("PerItemFee", 0m)],
            estimate.Fees.Select(f => (f.Type, f.Amount)));
        Assert.Equal("2026-12-22T21:15:02.000Z", estimate.EstimatedAt);
    }

    [Fact]
    public void Amazons_own_example_has_a_total_and_no_referral_line()
    {
        var estimate = AmazonFeesParser.Estimate(FeesModelExample)!;

        Assert.True(estimate.Succeeded);
        Assert.Equal(3.0m, estimate.TotalFees);
        Assert.Null(estimate.ReferralFee);
        Assert.Empty(estimate.Fees);
    }

    [Fact]
    public void A_client_error_inside_a_200_is_not_an_estimate_and_keeps_Amazons_message()
    {
        var estimate = AmazonFeesParser.Estimate(FeesClientError)!;

        Assert.False(estimate.Succeeded);
        Assert.Equal("ClientError", estimate.AmazonStatus);
        Assert.Null(estimate.TotalFees);
        Assert.Equal("InvalidParameterValue", estimate.ErrorCode);
        Assert.Equal("There is an client-side error. Please verify your inputs.", estimate.ErrorMessage);
    }

    [Fact]
    public void A_success_with_no_total_and_a_body_with_no_result_are_not_estimates()
    {
        Assert.False(AmazonFeesParser.Estimate("""{"payload":{"FeesEstimateResult":{"Status":"Success"}}}""")!.Succeeded);
        Assert.Null(AmazonFeesParser.Estimate("{}"));
        Assert.Null(AmazonFeesParser.Estimate("""{"errors":[{"code":"InvalidInput","message":"Incorrect Marketplace identifier."}]}"""));
    }

    [Fact]
    public void The_request_body_is_a_merchant_fulfilled_estimate_at_the_price_with_no_shipping_charge()
    {
        var body = JsonDocument.Parse(AmazonFeesParser.Body("ATVPDKIKX0DER", 24.99m, "USD", "ING-B0863TXGM3"))
            .RootElement.GetProperty("FeesEstimateRequest");

        Assert.Equal(
            ["MarketplaceId", "IsAmazonFulfilled", "PriceToEstimateFees", "Identifier"],
            body.EnumerateObject().Select(p => p.Name));
        Assert.Equal("ATVPDKIKX0DER", body.GetProperty("MarketplaceId").GetString());
        Assert.False(body.GetProperty("IsAmazonFulfilled").GetBoolean());
        Assert.Equal("ING-B0863TXGM3", body.GetProperty("Identifier").GetString());

        var price = body.GetProperty("PriceToEstimateFees");
        Assert.Equal(24.99m, price.GetProperty("ListingPrice").GetProperty("Amount").GetDecimal());
        Assert.Equal("USD", price.GetProperty("ListingPrice").GetProperty("CurrencyCode").GetString());
        Assert.Equal(0m, price.GetProperty("Shipping").GetProperty("Amount").GetDecimal());

        Assert.Equal("/products/fees/v0/items/B0863TXGM3/feesEstimate", AmazonFeesParser.Path("B0863TXGM3"));
    }

    [Theory]
    [InlineData("24.99", 24.99)]
    [InlineData(" 100 ", 100)]
    [InlineData("0.5", 0.5)]
    public void A_plain_price_is_read(string raw, double expected) =>
        Assert.Equal((decimal)expected, AmazonFeesParser.Price(raw));

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("0")]
    [InlineData("-5")]
    [InlineData("24.999")]
    [InlineData("1,000")]
    [InlineData("$24.99")]
    [InlineData("1e3")]
    [InlineData("abc")]
    public void Anything_else_is_not_a_price(string? raw) => Assert.Null(AmazonFeesParser.Price(raw));

    // ── Asking about fees ────────────────────────────────────────────────────────────────────

    [Fact]
    public async Task Fees_and_take_home_come_from_Amazons_total_in_one_request()
    {
        var amazon = new StubAmazon((200, FeesSample));
        var answer = await Service(amazon).FeesAsync("B0863TXGM3", "100.00");

        Assert.Equal("ok", answer.Status);
        Assert.Equal(100.00m, answer.Price);
        Assert.Equal(8.00m, answer.ReferralFee);
        Assert.Equal(1.80m, answer.OtherFees);
        Assert.Equal(9.80m, answer.TotalFees);
        Assert.Equal(90.20m, answer.TakeHome);
        Assert.Equal("USD", answer.Currency);

        var sent = Assert.Single(amazon.Requests);
        Assert.Equal(HttpMethod.Post, sent.Method);
        Assert.EndsWith("/products/fees/v0/items/B0863TXGM3/feesEstimate", sent.Url);

        var request = JsonDocument.Parse(sent.Body).RootElement.GetProperty("FeesEstimateRequest");
        Assert.False(request.GetProperty("IsAmazonFulfilled").GetBoolean());
        Assert.Equal(100.00m, request.GetProperty("PriceToEstimateFees").GetProperty("ListingPrice").GetProperty("Amount").GetDecimal());
    }

    [Fact]
    public async Task With_no_referral_line_only_the_total_and_take_home_are_stated()
    {
        var answer = await Service(new StubAmazon((200, FeesModelExample))).FeesAsync("B00V5DG6IQ", "10");

        Assert.Equal("ok", answer.Status);
        Assert.Null(answer.ReferralFee);
        Assert.Null(answer.OtherFees);
        Assert.Equal(3.0m, answer.TotalFees);
        Assert.Equal(7.0m, answer.TakeHome);
    }

    [Fact]
    public async Task Amazons_client_error_is_no_estimate_with_no_numbers()
    {
        var answer = await Service(new StubAmazon((200, FeesClientError))).FeesAsync("B0863TXGM3", "24.99");

        Assert.Equal("no_estimate", answer.Status);
        Assert.Contains("Please verify your inputs.", answer.Detail, StringComparison.Ordinal);
        Assert.Null(answer.TotalFees);
        Assert.Null(answer.TakeHome);
    }

    [Theory]
    [InlineData(429)]
    [InlineData(400)]
    [InlineData(503)]
    public async Task A_fee_throttle_or_refusal_is_unavailable_with_no_numbers_and_no_retry(int status)
    {
        var amazon = new StubAmazon((status, """{"errors":[{"code":"QuotaExceeded","message":"You exceeded your quota for the requested resource."}]}"""), (200, FeesSample));
        var answer = await Service(amazon).FeesAsync("B0863TXGM3", "24.99");

        Assert.Equal("unavailable", answer.Status);
        Assert.Null(answer.TotalFees);
        Assert.Null(answer.TakeHome);
        Assert.Single(amazon.Requests);
    }

    [Theory]
    [InlineData("B0863TXGM", "24.99")]
    [InlineData("B0863TXGM3", "")]
    [InlineData("B0863TXGM3", "0")]
    [InlineData("B0863TXGM3", "24.999")]
    public async Task A_bad_asin_or_price_is_refused_before_Amazon_is_asked(string asin, string price)
    {
        var amazon = new StubAmazon((200, FeesSample));

        Assert.Equal("bad_request", (await Service(amazon).FeesAsync(asin, price)).Status);
        Assert.Empty(amazon.Requests);
    }

    // ── The shapes the app was promised ──────────────────────────────────────────────────────

    [Fact]
    public async Task The_answers_have_the_promised_fields_and_carry_no_credential()
    {
        var restrictions = JsonSerializer.Serialize(AmazonSellabilityEndpoints.Describe(
            await Service(new StubAmazon((200, RestrictedFull))).RestrictionsAsync("B0863TXGM3", "new_new")));
        var fees = JsonSerializer.Serialize(AmazonSellabilityEndpoints.Describe(
            await Service(new StubAmazon((200, FeesSample))).FeesAsync("B0863TXGM3", "100")));

        var r = JsonDocument.Parse(restrictions).RootElement;
        Assert.Equal(["status", "allowed", "detail", "asin", "condition", "restrictions"], r.EnumerateObject().Select(p => p.Name));
        Assert.Equal(JsonValueKind.False, r.GetProperty("allowed").ValueKind);
        var reason = r.GetProperty("restrictions")[0].GetProperty("reasons")[0];
        Assert.Equal(["message", "reasonCode", "links"], reason.EnumerateObject().Select(p => p.Name));
        Assert.Equal(["resource", "verb", "title", "type"], reason.GetProperty("links")[0].EnumerateObject().Select(p => p.Name));

        var f = JsonDocument.Parse(fees).RootElement;
        Assert.Equal(
            ["status", "detail", "asin", "price", "currency", "fulfillment", "referralFee", "otherFees", "totalFees", "takeHome", "fees", "estimatedAt"],
            f.EnumerateObject().Select(p => p.Name));
        Assert.Equal("merchant", f.GetProperty("fulfillment").GetString());
        Assert.Equal(90.20m, f.GetProperty("takeHome").GetDecimal());

        // An answer that could not be given says so with nulls, not zeros.
        var unknown = JsonDocument.Parse(JsonSerializer.Serialize(AmazonSellabilityEndpoints.Describe(
            await Service(new StubAmazon((429, "{}"))).RestrictionsAsync("B0863TXGM3", "new_new")))).RootElement;
        Assert.Equal(JsonValueKind.Null, unknown.GetProperty("allowed").ValueKind);

        foreach (var secret in new[] { "NotARealSecret", "NotARealRefreshToken", "StubAccessToken", "A1SELLERTOKEN" })
        {
            Assert.DoesNotContain(secret, restrictions, StringComparison.Ordinal);
            Assert.DoesNotContain(secret, fees, StringComparison.Ordinal);
        }
    }

    // ── Stand-ins ────────────────────────────────────────────────────────────────────────────

    private static AmazonSellabilityService Service(StubAmazon amazon, bool sandbox = false, string sellerId = "A1SELLERTOKEN")
    {
        var options = new AmazonOptions
        {
            ClientId = "amzn1.application-oa2-client.stub", ClientSecret = "amzn1.oa2-cs.v1.NotARealSecret",
            RefreshToken = "Atzr|NotARealRefreshToken", MarketplaceId = "ATVPDKIKX0DER", SellerId = sellerId,
            Sandbox = sandbox,
        };
        var log = new ActionLog();
        return new AmazonSellabilityService(new AmazonService(options, new StubFactory(amazon), log), log);
    }

    private sealed record Sent(HttpMethod Method, string Url, string Body);

    private sealed class StubAmazon(params (int Status, string Body)[] answers) : HttpMessageHandler
    {
        private readonly Queue<(int Status, string Body)> _answers = new(answers);

        public List<Sent> Requests { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var url = request.RequestUri!.AbsoluteUri;

            if (url.StartsWith(AmazonEndpoints.LwaTokenUrl, StringComparison.Ordinal))
                return Json(200, """{"access_token":"Atza|StubAccessToken","token_type":"bearer","expires_in":3600}""");

            // Two reads. The only POST allowed through is the fee estimate; a PUT, PATCH or DELETE
            // arriving here, or a POST to anywhere else, is a bug worth failing on.
            if (request.Method == HttpMethod.Post)
                Assert.EndsWith("/feesEstimate", request.RequestUri.AbsolutePath, StringComparison.Ordinal);
            else
                Assert.Equal(HttpMethod.Get, request.Method);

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
