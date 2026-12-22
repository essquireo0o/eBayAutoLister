using System.Text.Json;
using Microsoft.Extensions.Configuration;
using ING_eBay_AutoLister.Models;
using ING_eBay_AutoLister.Services;
using Microsoft.Data.Sqlite;

namespace ING_eBay_AutoLister.Tests;

/// <summary>
/// Whose Amazon account the hosted deployment's one seller connection is, and where the agreement to
/// create real listings on it lives.
/// </summary>
/// <remarks>
/// The failure these exist to prevent was observed on production: a non-owner account signed in and
/// the Amazon routes answered with the owner's connection. With consent recorded, that is any user
/// creating listings on the owner's seller account.
/// </remarks>
public class AmazonAccessTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "ing-amazon-access", Guid.NewGuid().ToString("N"));

    public AmazonAccessTests() => Directory.CreateDirectory(_root);

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        try { Directory.Delete(_root, recursive: true); } catch { /* a temp folder, not the point */ }
        GC.SuppressFinalize(this);
    }

    private static AmazonAccessOptions Hosted(string owner) => new(Hosted: true, OwnerUserId: owner);

    // ── The rule ─────────────────────────────────────────────────────────────────────────────

    [Fact]
    public void The_desktop_build_has_no_gate_because_it_has_no_users()
    {
        var decision = AmazonAccess.Decide(new AmazonAccessOptions(Hosted: false, OwnerUserId: ""), currentUserId: null);

        Assert.True(decision.Allowed);
        Assert.Equal("desktop", decision.Code);
    }

    [Fact]
    public void On_hosted_the_owner_is_allowed()
    {
        var decision = AmazonAccess.Decide(Hosted("7"), currentUserId: 7);

        Assert.True(decision.Allowed);
        Assert.Equal("owner", decision.Code);
    }

    [Theory]
    [InlineData(8L)]
    [InlineData(1L)]
    [InlineData(70L)]
    public void On_hosted_every_other_user_is_refused(long someoneElse)
    {
        var decision = AmazonAccess.Decide(Hosted("7"), someoneElse);

        Assert.False(decision.Allowed);
        Assert.Equal(AmazonAccess.RefusedState, decision.State);
        Assert.Equal("not_owner", decision.Code);
        Assert.Contains("Nothing was sent to Amazon", decision.Headline, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("nick")]
    [InlineData("0")]
    [InlineData("-7")]
    [InlineData("7.0")]
    public void An_unset_or_unreadable_owner_refuses_everybody(string configured)
    {
        // Closed by default. The mistake to avoid is the opposite one: an unset owner read as "no
        // restriction", which is exactly the state production was found in.
        foreach (var user in new long?[] { 1, 7, null })
        {
            var decision = AmazonAccess.Decide(Hosted(configured), user);
            Assert.False(decision.Allowed);
            Assert.Equal("owner_not_configured", decision.Code);
        }
    }

    [Fact]
    public void Nobody_signed_in_is_refused_even_with_an_owner_set()
    {
        var decision = AmazonAccess.Decide(Hosted("7"), currentUserId: null);

        Assert.False(decision.Allowed);
        Assert.Equal("not_signed_in", decision.Code);
    }

    [Fact]
    public void The_owner_is_read_from_the_Credentials_section()
    {
        var configuration = new Microsoft.Extensions.Configuration.ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { ["Credentials:AmazonOwnerUserId"] = " 12 " })
            .Build();

        var options = AmazonAccessOptions.FromConfiguration(configuration, hosted: true);

        Assert.Equal(12, options.OwnerId);
        Assert.Equal("Credentials:AmazonOwnerUserId", AmazonAccessOptions.OwnerSetting);
    }

    [Fact]
    public void A_refusal_reads_the_same_to_a_client_of_either_route_family()
    {
        var json = JsonSerializer.SerializeToElement(AmazonAccess.Describe(AmazonAccess.Decide(Hosted("7"), 8)));

        // The submit routes answer with "state" and the fill routes with "status".
        Assert.Equal("not_your_amazon_account", json.GetProperty("state").GetString());
        Assert.Equal("not_your_amazon_account", json.GetProperty("status").GetString());
        Assert.False(json.GetProperty("awaitingAmazon").GetBoolean());
        Assert.False(json.GetProperty("canSubmit").GetBoolean());
        Assert.NotEqual("", json.GetProperty("headline").GetString());

        foreach (var forbidden in AmazonSubmissionWords.ForbiddenWords)
            Assert.DoesNotContain(forbidden, json.GetRawText(), StringComparison.OrdinalIgnoreCase);
    }

    // ── The agreement, on the hosted build ───────────────────────────────────────────────────

    private ServerAmazonConsent Consent(string owner) =>
        new(Path.Combine(_root, "ing_listing_engine.db"), Hosted(owner));

    private static AmazonOptions Production(IAmazonConsent consent) => new AmazonOptions
    {
        ClientId = "id", ClientSecret = "secret", RefreshToken = "refresh",
        MarketplaceId = "ATVPDKIKX0DER", SellerId = "A2EXAMPLE", Sandbox = false,
    }.WithLiveConsent(() => consent.At);

    [Fact]
    public void An_agreement_given_while_the_process_runs_is_seen_by_the_guard_at_once()
    {
        var consent = Consent("7");
        var options = Production(consent);   // built ONCE, the way the app builds it at startup

        Assert.Equal("production_refused", AmazonSubmitGuard.Check(options)!.Code);

        consent.Record(agree: true, userId: 7);
        Assert.Null(AmazonSubmitGuard.Check(options));

        consent.Record(agree: false, userId: 7);
        Assert.Equal("production_refused", AmazonSubmitGuard.Check(options)!.Code);
    }

    [Fact]
    public void The_agreement_survives_the_process_being_replaced()
    {
        Consent("7").Record(agree: true, userId: 7);
        SqliteConnection.ClearAllPools();

        // A new object over the same file: what a container restart is.
        var afterRestart = Consent("7");

        Assert.NotEqual("", afterRestart.At);
        Assert.Null(AmazonSubmitGuard.Check(Production(afterRestart)));
    }

    [Theory]
    [InlineData(8L)]
    [InlineData(null)]
    public void Nobody_but_the_owner_can_record_or_withdraw_it(long? someoneElse)
    {
        var consent = Consent("7");

        Assert.Throws<InvalidOperationException>(() => consent.Record(agree: true, userId: someoneElse));
        Assert.Equal("", consent.At);

        consent.Record(agree: true, userId: 7);
        Assert.Throws<InvalidOperationException>(() => consent.Record(agree: false, userId: someoneElse));
        Assert.NotEqual("", consent.At);
    }

    [Fact]
    public void A_new_owner_does_not_inherit_the_previous_owners_agreement()
    {
        Consent("7").Record(agree: true, userId: 7);

        // Credentials__AmazonOwnerUserId is pointed at a different account. They never agreed.
        Assert.Equal("", Consent("9").At);
        Assert.Equal("", Consent("").At);
    }

    [Fact]
    public void With_no_owner_configured_nothing_can_be_agreed_to()
    {
        var consent = Consent("");

        Assert.Throws<InvalidOperationException>(() => consent.Record(agree: true, userId: 7));
        Assert.Equal("", consent.At);
    }

    // ── The agreement, on the desktop build ──────────────────────────────────────────────────

    [Fact]
    public void On_the_desktop_the_tick_box_takes_effect_without_a_restart()
    {
        var store   = new CredentialsStore(Path.Combine(_root, "credentials.json"));
        var consent = new StoredAmazonConsent(store, configured: "");
        var options = Production(consent);

        Assert.NotNull(AmazonSubmitGuard.Check(options));

        // What the Amazon page's Save does.
        store.Save(new CredentialsPatch { AmazonProductionConsent = true });
        Assert.Null(AmazonSubmitGuard.Check(options));

        consent.Record(agree: false, userId: null);
        Assert.NotNull(AmazonSubmitGuard.Check(options));
        Assert.Equal("", store.GetPublicFields().AmazonProductionConsentAt);
    }

    [Fact]
    public void Options_built_by_hand_still_answer_with_the_value_they_were_given()
    {
        var options = new AmazonOptions { ProductionConsentAt = "2026-08-24 14:00:00Z" };

        Assert.Equal("2026-08-24 14:00:00Z", options.ProductionConsentAt);
        Assert.Equal("", new AmazonOptions().ProductionConsentAt);
    }

    // ── /api/amazon/access ───────────────────────────────────────────────────────────────────

    private static JsonElement Access(AmazonAccessDecision decision, AmazonOptions options) =>
        JsonSerializer.SerializeToElement(AmazonAccessEndpoints.Describe(decision, options));

    private static readonly AmazonAccessDecision Owner = AmazonAccess.Decide(Hosted("7"), 7);

    [Fact]
    public void The_owner_on_production_without_an_agreement_is_asked_for_one()
    {
        var json = Access(Owner, Production(Consent("7")));

        Assert.False(json.GetProperty("canList").GetBoolean());
        Assert.True(json.GetProperty("needsConsent").GetBoolean());
        Assert.True(json.GetProperty("configured").GetBoolean());
        Assert.Equal("Production", json.GetProperty("environment").GetString());
        Assert.Equal(JsonValueKind.Null, json.GetProperty("consentAt").ValueKind);
        Assert.Equal("needs_consent", json.GetProperty("state").GetString());
    }

    [Fact]
    public void The_owner_who_agreed_can_list_and_is_told_when_they_agreed()
    {
        var consent = Consent("7");
        consent.Record(agree: true, userId: 7);

        var json = Access(Owner, Production(consent));

        Assert.True(json.GetProperty("canList").GetBoolean());
        Assert.False(json.GetProperty("needsConsent").GetBoolean());
        Assert.Equal(consent.At, json.GetProperty("consentAt").GetString());
        Assert.Equal("ok", json.GetProperty("state").GetString());
    }

    [Fact]
    public void Somebody_else_is_told_nothing_about_the_owners_account()
    {
        var consent = Consent("7");
        consent.Record(agree: true, userId: 7);

        var json = Access(AmazonAccess.Decide(Hosted("7"), 8), Production(consent));

        Assert.False(json.GetProperty("canList").GetBoolean());
        Assert.False(json.GetProperty("configured").GetBoolean());
        Assert.False(json.GetProperty("needsConsent").GetBoolean());
        Assert.Equal(JsonValueKind.Null, json.GetProperty("consentAt").ValueKind);
        Assert.Equal("not_your_amazon_account", json.GetProperty("state").GetString());
    }

    [Fact]
    public void An_unconfigured_deployment_cannot_list_and_says_which_value_is_missing()
    {
        var json = Access(Owner, new AmazonOptions());

        Assert.False(json.GetProperty("canList").GetBoolean());
        Assert.False(json.GetProperty("configured").GetBoolean());
        Assert.Equal("Sandbox", json.GetProperty("environment").GetString());
        Assert.Equal("not_configured", json.GetProperty("state").GetString());
    }

    [Fact]
    public void The_access_answer_never_carries_a_credential()
    {
        var options = new AmazonOptions
        {
            ClientId = "amzn1.application-oa2-client.CLIENTID", ClientSecret = "amzn1.oa2-cs.v1.SECRETVALUE",
            RefreshToken = "Atzr|REFRESHVALUE", MarketplaceId = "ATVPDKIKX0DER", SellerId = "A1SELLERTOKEN",
            Sandbox = false, ProductionConsentAt = "2026-12-22 10:00:00Z",
        };

        var raw = Access(Owner, options).GetRawText();

        foreach (var secret in new[] { "CLIENTID", "SECRETVALUE", "REFRESHVALUE", "A1SELLERTOKEN", "ATVPDKIKX0DER" })
            Assert.DoesNotContain(secret, raw, StringComparison.Ordinal);
    }

    // ── The settings save ────────────────────────────────────────────────────────────────────

    [Fact]
    public void A_save_that_names_no_Amazon_field_is_not_an_Amazon_save()
    {
        Assert.False(AmazonAccess.TouchesAmazon(new CredentialsPatch { DefaultPostalCode = "02360" }));
        Assert.True(AmazonAccess.TouchesAmazon(new CredentialsPatch { AmazonProductionConsent = false }));
        Assert.True(AmazonAccess.TouchesAmazon(new CredentialsPatch { AmazonSandbox = false }));
        Assert.True(AmazonAccess.TouchesAmazon(new CredentialsPatch { AmazonRefreshToken = "" }));
    }

    // ── The offer payload (Listings Items API 2021-08-01, LISTING_OFFER_ONLY) ────────────────

    [Fact]
    public void A_merchant_fulfilled_offer_is_the_body_Amazon_documents()
    {
        var body = AmazonOfferPayload.BuildOffer(new AmazonOfferRequest
        {
            Asin = "b08n5wrwnw", Sku = "ING-TEST-001", Condition = "used_good", Price = 30.00m, Quantity = 5,
        }, "ATVPDKIKX0DER");

        // Amazon's own offer-only example ("Submit Listings data"), with this offer's values.
        var documented = JsonDocument.Parse("""
            {
              "productType": "PRODUCT",
              "requirements": "LISTING_OFFER_ONLY",
              "attributes": {
                "merchant_suggested_asin": [ { "value": "B08N5WRWNW", "marketplace_id": "ATVPDKIKX0DER" } ],
                "condition_type": [ { "value": "used_good", "marketplace_id": "ATVPDKIKX0DER" } ],
                "purchasable_offer": [
                  {
                    "audience": "ALL",
                    "currency": "USD",
                    "marketplace_id": "ATVPDKIKX0DER",
                    "our_price": [ { "schedule": [ { "value_with_tax": 30.00 } ] } ]
                  }
                ],
                "fulfillment_availability": [ { "fulfillment_channel_code": "DEFAULT", "quantity": 5 } ]
              }
            }
            """).RootElement;

        Assert.Equal(Canonical(documented), Canonical(JsonDocument.Parse(AmazonOfferPayload.ToJson(body)).RootElement));
    }

    /// <summary>JSON with numbers normalised, so 30.00 and 30.0 compare equal and a real difference does not.</summary>
    private static string Canonical(JsonElement element) => element.ValueKind switch
    {
        JsonValueKind.Object => "{" + string.Join(",", element.EnumerateObject()
            .OrderBy(p => p.Name, StringComparer.Ordinal)
            .Select(p => $"\"{p.Name}\":{Canonical(p.Value)}")) + "}",
        JsonValueKind.Array  => "[" + string.Join(",", element.EnumerateArray().Select(Canonical)) + "]",
        JsonValueKind.Number => element.GetDecimal().ToString("0.####", System.Globalization.CultureInfo.InvariantCulture),
        _ => element.GetRawText(),
    };
}
