using System.Globalization;
using System.Text.Json;
using ING_eBay_AutoLister.Services;
using Microsoft.Extensions.Configuration;

namespace ING_eBay_AutoLister.Tests;

/// <summary>
/// What each RevenueCat event does to the subscriptions table, who it is applied to, and what the
/// Pro check and the two metered gates then decide. No server here — the header check and the
/// endpoints over real HTTP are in <see cref="RevenueCatEndpointTests"/>.
/// </summary>
public class RevenueCatWebhookTests
{
    private static readonly DateTimeOffset Start = new(2026, 12, 22, 12, 0, 0, TimeSpan.Zero);
    private const long Seller = 42;

    /// <summary>The accounts that exist. An id that merely parses is not an account.</summary>
    private static readonly Func<long, bool> Known = id => id is Seller or 43;

    // ── The header ───────────────────────────────────────────────────────────────────────────

    [Fact]
    public void The_configured_secret_is_accepted_bare_or_as_a_bearer_token()
    {
        Assert.True(RevenueCat.IsAuthorized("s3cret-value", "s3cret-value"));
        Assert.True(RevenueCat.IsAuthorized("Bearer s3cret-value", "s3cret-value"));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("s3cret-valu")]
    [InlineData("s3cret-value-and-more")]
    [InlineData("S3CRET-VALUE")]
    [InlineData("Bearer")]
    [InlineData("Bearer wrong")]
    [InlineData("Basic s3cret-value")]
    public void Anything_else_is_refused(string? header)
    {
        Assert.False(RevenueCat.IsAuthorized(header, "s3cret-value"));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public void With_no_secret_configured_nothing_is_accepted_not_even_an_empty_header(string? secret)
    {
        // An unset variable must close the webhook, not open it.
        Assert.False(RevenueCat.IsAuthorized("", secret));
        Assert.False(RevenueCat.IsAuthorized("anything", secret));
        Assert.False(RevenueCat.IsAuthorized("Bearer ", secret));
    }

    // ── Each event type ──────────────────────────────────────────────────────────────────────

    [Theory]
    [InlineData("INITIAL_PURCHASE")]
    [InlineData("RENEWAL")]
    [InlineData("PRODUCT_CHANGE")]
    [InlineData("UNCANCELLATION")]
    public void A_purchase_renewal_change_or_uncancellation_makes_the_account_pro_until_the_period_end(string type)
    {
        var store = SubscriptionStoreTests.New(out _);

        var result = RevenueCat.Apply(Event(type, expires: Start.AddDays(7)), store, Known);

        Assert.Equal(WebhookOutcome.Applied, result.Outcome);
        Assert.Equal(Seller, result.UserId);

        var row = store.Find(Seller)!;
        Assert.Equal(SubscriptionStatus.Active, row.Status);
        Assert.Equal(Start.AddDays(7), row.CurrentPeriodEnd);
        Assert.Equal("3337", row.ProductId);
        Assert.Equal("pro", row.Entitlement);
        Assert.Equal(type, row.LastEventType);
        Assert.True(store.IsPro(Seller));
    }

    [Fact]
    public void A_cancellation_is_recorded_but_pro_runs_to_the_end_of_what_was_paid_for()
    {
        var store = SubscriptionStoreTests.New(out var clock);
        RevenueCat.Apply(Event("INITIAL_PURCHASE", expires: Start.AddDays(7)), store, Known);

        var result = RevenueCat.Apply(Event("CANCELLATION", expires: Start.AddDays(7), at: Start.AddDays(1)), store, Known);

        Assert.Equal(WebhookOutcome.Applied, result.Outcome);
        Assert.Equal(SubscriptionStatus.Cancelled, store.Find(Seller)!.Status);
        Assert.True(store.IsPro(Seller));

        clock.Now = Start.AddDays(7).AddMinutes(1);
        Assert.False(store.IsPro(Seller));
    }

    [Fact]
    public void A_refund_arrives_as_a_cancellation_whose_period_has_already_ended_and_ends_pro_at_once()
    {
        var store = SubscriptionStoreTests.New(out var clock);
        RevenueCat.Apply(Event("INITIAL_PURCHASE", expires: Start.AddDays(7)), store, Known);

        clock.Now = Start.AddDays(2);
        RevenueCat.Apply(Event("CANCELLATION", expires: Start.AddDays(2).AddMinutes(-1), at: Start.AddDays(2)), store, Known);

        Assert.False(store.IsPro(Seller));
    }

    [Fact]
    public void An_expiration_ends_pro()
    {
        var store = SubscriptionStoreTests.New(out var clock);
        RevenueCat.Apply(Event("INITIAL_PURCHASE", expires: Start.AddDays(7)), store, Known);
        Assert.True(store.IsPro(Seller));

        clock.Now = Start.AddDays(7);
        var result = RevenueCat.Apply(Event("EXPIRATION", expires: Start.AddDays(7), at: Start.AddDays(7)), store, Known);

        Assert.Equal(WebhookOutcome.Applied, result.Outcome);
        Assert.Equal(SubscriptionStatus.Expired, store.Find(Seller)!.Status);
        Assert.False(store.IsPro(Seller));
    }

    [Fact]
    public void A_billing_issue_keeps_pro_until_the_period_end()
    {
        var store = SubscriptionStoreTests.New(out var clock);
        RevenueCat.Apply(Event("INITIAL_PURCHASE", expires: Start.AddDays(7)), store, Known);

        RevenueCat.Apply(Event("BILLING_ISSUE", expires: Start.AddDays(7), at: Start.AddDays(6)), store, Known);

        Assert.Equal(SubscriptionStatus.BillingIssue, store.Find(Seller)!.Status);
        clock.Now = Start.AddDays(6).AddHours(12);
        Assert.True(store.IsPro(Seller));
        clock.Now = Start.AddDays(7).AddSeconds(1);
        Assert.False(store.IsPro(Seller));
    }

    [Fact]
    public void A_billing_issue_with_a_grace_period_keeps_pro_through_it()
    {
        var store = SubscriptionStoreTests.New(out var clock);
        RevenueCat.Apply(Event("INITIAL_PURCHASE", expires: Start.AddDays(7)), store, Known);

        RevenueCat.Apply(Event("BILLING_ISSUE", expires: Start.AddDays(7), at: Start.AddDays(7),
                               extra: $"\"grace_period_expiration_at_ms\": {Ms(Start.AddDays(10))},"), store, Known);

        Assert.Equal(Start.AddDays(10), store.Find(Seller)!.CurrentPeriodEnd);
        clock.Now = Start.AddDays(9);
        Assert.True(store.IsPro(Seller));
    }

    [Theory]
    [InlineData("TEST")]
    [InlineData("NON_RENEWING_PURCHASE")]
    [InlineData("SUBSCRIPTION_PAUSED")]
    [InlineData("TRANSFER")]
    [InlineData("SOMETHING_REVENUECAT_ADDS_NEXT_YEAR")]
    public void A_type_this_server_does_not_act_on_is_ignored_and_writes_nothing(string type)
    {
        var store = SubscriptionStoreTests.New(out _);

        var result = RevenueCat.Apply(Event(type, expires: Start.AddDays(7)), store, Known);

        Assert.Equal(WebhookOutcome.IgnoredType, result.Outcome);
        Assert.Equal(0, store.CountRows());
    }

    [Theory]
    [InlineData("")]
    [InlineData("not json")]
    [InlineData("[]")]
    [InlineData("{}")]
    [InlineData("{\"event\": 7}")]
    [InlineData("{\"event\": {}}")]
    public void A_body_that_is_not_an_event_writes_nothing(string body)
    {
        var store = SubscriptionStoreTests.New(out _);

        Assert.Equal(WebhookOutcome.Malformed, RevenueCat.Apply(body, store, Known).Outcome);
        Assert.Equal(0, store.CountRows());
    }

    // ── Which entitlement ────────────────────────────────────────────────────────────────────

    [Fact]
    public void A_purchase_of_some_other_entitlement_does_not_make_anyone_pro()
    {
        var store = SubscriptionStoreTests.New(out _);

        var result = RevenueCat.Apply(Event("INITIAL_PURCHASE", expires: Start.AddDays(7), entitlements: "[\"stickers\"]"), store, Known);

        Assert.Equal(WebhookOutcome.IgnoredEntitlement, result.Outcome);
        Assert.False(store.IsPro(Seller));
    }

    [Fact]
    public void A_purchase_that_names_no_entitlement_at_all_does_not_grant_pro()
    {
        // A product not yet attached to the entitlement in RevenueCat's dashboard arrives like this.
        var store = SubscriptionStoreTests.New(out _);

        var result = RevenueCat.Apply(Event("INITIAL_PURCHASE", expires: Start.AddDays(7), entitlements: "null"), store, Known);

        Assert.Equal(WebhookOutcome.IgnoredEntitlement, result.Outcome);
        Assert.Equal(0, store.CountRows());
    }

    [Fact]
    public void An_expiration_that_names_no_entitlement_still_ends_a_subscription_already_recorded()
    {
        var store = SubscriptionStoreTests.New(out _);
        RevenueCat.Apply(Event("INITIAL_PURCHASE", expires: Start.AddDays(7)), store, Known);

        var result = RevenueCat.Apply(Event("EXPIRATION", expires: Start, at: Start.AddHours(1), entitlements: "null"), store, Known);

        Assert.Equal(WebhookOutcome.Applied, result.Outcome);
        Assert.False(store.IsPro(Seller));
        Assert.Equal("pro", store.Find(Seller)!.Entitlement);
    }

    [Fact]
    public void The_entitlement_that_means_pro_is_configurable_and_the_older_single_field_is_read_too()
    {
        var store = SubscriptionStoreTests.New(out _);
        var configured = RevenueCat.EntitlementsFrom(Config((RevenueCat.EntitlementSetting, "snapraisal_pro, pro")));

        var body = Event("INITIAL_PURCHASE", expires: Start.AddDays(7), entitlements: "null",
                         extra: "\"entitlement_id\": \"snapraisal_pro\",");
        var result = RevenueCat.Apply(body, store, Known, configured);

        Assert.Equal(WebhookOutcome.Applied, result.Outcome);
        Assert.Equal("snapraisal_pro", store.Find(Seller)!.Entitlement);
        Assert.Equal(["pro"], RevenueCat.EntitlementsFrom(Config()));
    }

    // ── Which account ────────────────────────────────────────────────────────────────────────

    [Fact]
    public void An_id_that_is_not_an_ing_account_is_answered_and_writes_nothing()
    {
        var store = SubscriptionStoreTests.New(out _);

        var result = RevenueCat.Apply(Event("INITIAL_PURCHASE", expires: Start.AddDays(7), appUserId: "999"), store, Known);

        Assert.Equal(WebhookOutcome.UnknownUser, result.Outcome);
        Assert.Equal(0, store.CountRows());
    }

    [Fact]
    public void An_anonymous_revenuecat_id_is_matched_through_the_original_id()
    {
        var store = SubscriptionStoreTests.New(out _);

        var body = Event("INITIAL_PURCHASE", expires: Start.AddDays(7), appUserId: "$RCAnonymousID:8f2c",
                         extra: "\"original_app_user_id\": \"42\",");
        var result = RevenueCat.Apply(body, store, Known);

        Assert.Equal(WebhookOutcome.Applied, result.Outcome);
        Assert.Equal(Seller, result.UserId);
        Assert.True(store.IsPro(Seller));
    }

    [Fact]
    public void An_account_is_matched_through_the_aliases_array()
    {
        var store = SubscriptionStoreTests.New(out _);

        var body = Event("RENEWAL", expires: Start.AddDays(7), appUserId: "$RCAnonymousID:8f2c",
                         extra: "\"original_app_user_id\": \"$RCAnonymousID:8f2c\", \"aliases\": [\"$RCAnonymousID:8f2c\", \"777\", \"42\"],");
        var result = RevenueCat.Apply(body, store, Known);

        Assert.Equal(WebhookOutcome.Applied, result.Outcome);
        Assert.Equal(Seller, result.UserId);
    }

    [Fact]
    public void One_purchase_makes_one_account_pro_even_when_two_real_accounts_are_named()
    {
        var store = SubscriptionStoreTests.New(out _);

        var body = Event("INITIAL_PURCHASE", expires: Start.AddDays(7), appUserId: "42",
                         extra: "\"aliases\": [\"42\", \"43\"],");
        RevenueCat.Apply(body, store, Known);

        Assert.True(store.IsPro(42));
        Assert.False(store.IsPro(43));
    }

    [Theory]
    [InlineData("42", 42L)]
    [InlineData("007", 7L)]
    [InlineData("0", null)]
    [InlineData("-42", null)]
    [InlineData("+42", null)]
    [InlineData(" 42", null)]
    [InlineData("42.0", null)]
    [InlineData("4e2", null)]
    [InlineData("$RCAnonymousID:42", null)]
    [InlineData("99999999999999999999999", null)]
    [InlineData("", null)]
    [InlineData(null, null)]
    public void Only_a_plain_positive_number_is_an_account_id(string? appUserId, long? expected)
    {
        Assert.Equal(expected, RevenueCat.AccountId(appUserId));
    }

    // ── Order ────────────────────────────────────────────────────────────────────────────────

    [Fact]
    public void A_renewal_delivered_after_the_expiration_that_followed_it_does_not_bring_pro_back()
    {
        var store = SubscriptionStoreTests.New(out var clock);
        RevenueCat.Apply(Event("INITIAL_PURCHASE", expires: Start.AddDays(7)), store, Known);
        clock.Now = Start.AddDays(8);
        RevenueCat.Apply(Event("EXPIRATION", expires: Start.AddDays(7), at: Start.AddDays(7)), store, Known);

        var late = RevenueCat.Apply(Event("RENEWAL", expires: Start.AddDays(14), at: Start.AddDays(6)), store, Known);

        Assert.Equal(WebhookOutcome.Stale, late.Outcome);
        Assert.False(store.IsPro(Seller));
    }

    [Fact]
    public void The_same_event_delivered_twice_leaves_one_row_and_the_same_answer()
    {
        var store = SubscriptionStoreTests.New(out _);
        var body = Event("INITIAL_PURCHASE", expires: Start.AddDays(7));

        RevenueCat.Apply(body, store, Known);
        var again = RevenueCat.Apply(body, store, Known);

        Assert.Equal(WebhookOutcome.Applied, again.Outcome);
        Assert.Equal(1, store.CountRows());
        Assert.True(store.IsPro(Seller));
    }

    // ── The Pro check and its backstop ───────────────────────────────────────────────────────

    [Fact]
    public void With_no_secret_key_the_check_reads_the_table_and_never_calls_revenuecat()
    {
        var store = SubscriptionStoreTests.New(out _);
        var client = new FakeClient(configured: false);
        var entitlements = new SubscriptionEntitlements(store, client);

        Assert.False(entitlements.IsPro(Seller));
        RevenueCat.Apply(Event("INITIAL_PURCHASE", expires: Start.AddDays(7)), store, Known);
        Assert.True(entitlements.IsPro(Seller));
        Assert.Equal(0, client.Calls);
    }

    [Fact]
    public async Task With_no_row_the_status_asks_revenuecat_once_and_keeps_what_it_learns()
    {
        var store = SubscriptionStoreTests.New(out _);
        var client = new FakeClient { Answer = new RevenueCatEntitlement(true, Start.AddDays(7), "pro") };
        var entitlements = new SubscriptionEntitlements(store, client);

        var view = await entitlements.StatusAsync(Seller);

        Assert.True(view.Pro);
        Assert.Equal(SubscriptionStatus.Active, view.Status);
        Assert.Equal(Start.AddDays(7), view.ExpiresAt);
        Assert.Equal("REST_BACKSTOP", store.Find(Seller)!.LastEventType);

        // Now in the table: the next check does not go back to RevenueCat.
        Assert.True(entitlements.IsPro(Seller));
        Assert.Equal(1, client.Calls);
    }

    [Fact]
    public async Task Revenuecat_saying_no_is_remembered_so_it_is_not_asked_on_every_request()
    {
        var store = SubscriptionStoreTests.New(out _);
        var client = new FakeClient { Answer = new RevenueCatEntitlement(false, null, "") };
        var entitlements = new SubscriptionEntitlements(store, client);

        Assert.False((await entitlements.StatusAsync(Seller)).Pro);
        Assert.False((await entitlements.StatusAsync(Seller)).Pro);
        Assert.False(entitlements.IsPro(Seller));

        Assert.Equal(1, client.Calls);
        Assert.Equal(0, store.CountRows());
    }

    [Fact]
    public async Task Revenuecat_being_down_means_not_pro_and_not_an_error()
    {
        var store = SubscriptionStoreTests.New(out _);
        var client = new FakeClient { Throws = true };
        var entitlements = new SubscriptionEntitlements(store, client);

        var view = await entitlements.StatusAsync(Seller);

        Assert.False(view.Pro);
        Assert.Equal("none", view.Status);
        Assert.False(entitlements.IsPro(Seller));
    }

    [Fact]
    public async Task A_backstop_reading_does_not_outrank_the_webhook_that_arrives_after_it()
    {
        var store = SubscriptionStoreTests.New(out var clock);
        var client = new FakeClient { Answer = new RevenueCatEntitlement(true, Start.AddDays(7), "pro") };
        var entitlements = new SubscriptionEntitlements(store, client);

        clock.Now = Start.AddMinutes(5);
        await entitlements.StatusAsync(Seller);

        // The purchase's own webhook, stamped before the reading was taken, must still land.
        var result = RevenueCat.Apply(Event("INITIAL_PURCHASE", expires: Start.AddDays(7), at: Start), store, Known);

        Assert.Equal(WebhookOutcome.Applied, result.Outcome);
        Assert.Equal("INITIAL_PURCHASE", store.Find(Seller)!.LastEventType);
        Assert.Equal("3337", store.Find(Seller)!.ProductId);
    }

    [Fact]
    public async Task A_period_that_ran_out_with_no_word_is_rechecked_and_a_missed_renewal_is_recovered()
    {
        var store = SubscriptionStoreTests.New(out var clock);
        RevenueCat.Apply(Event("INITIAL_PURCHASE", expires: Start.AddDays(7)), store, Known);
        var client = new FakeClient { Answer = new RevenueCatEntitlement(true, Start.AddDays(14), "pro") };
        var entitlements = new SubscriptionEntitlements(store, client);

        clock.Now = Start.AddDays(7).AddHours(1);
        var view = await entitlements.StatusAsync(Seller);

        Assert.True(view.Pro);
        Assert.Equal(Start.AddDays(14), view.ExpiresAt);
    }

    [Fact]
    public async Task The_status_reports_what_the_app_reads()
    {
        var store = SubscriptionStoreTests.New(out var clock);
        var entitlements = new SubscriptionEntitlements(store);

        var none = await entitlements.StatusAsync(Seller);
        Assert.False(none.Pro);
        Assert.Equal("none", none.Status);
        Assert.Null(none.ExpiresAt);
        Assert.Equal(new SubscriptionLimits(3, 30), none.Limits);
        Assert.Equal(new SubscriptionFeatures(false, false, false), none.Features);

        RevenueCat.Apply(Event("INITIAL_PURCHASE", expires: Start.AddDays(7)), store, Known);
        var pro = await entitlements.StatusAsync(Seller);
        Assert.True(pro.Pro);
        Assert.True(pro.WillRenew);
        Assert.Equal(new SubscriptionLimits(100, 3100), pro.Limits);
        Assert.Equal(new SubscriptionFeatures(true, true, true), pro.Features);

        RevenueCat.Apply(Event("CANCELLATION", expires: Start.AddDays(7), at: Start.AddDays(1)), store, Known);
        var cancelled = await entitlements.StatusAsync(Seller);
        Assert.True(cancelled.Pro);
        Assert.False(cancelled.WillRenew);
        Assert.Equal(SubscriptionStatus.Cancelled, cancelled.Status);

        // Past the date with no EXPIRATION event yet: reported expired, not "cancelled but not Pro".
        clock.Now = Start.AddDays(8);
        var lapsed = await entitlements.StatusAsync(Seller);
        Assert.False(lapsed.Pro);
        Assert.Equal(SubscriptionStatus.Expired, lapsed.Status);
        Assert.Equal(new SubscriptionFeatures(false, false, false), lapsed.Features);
    }

    // ── The gates ────────────────────────────────────────────────────────────────────────────

    [Fact]
    public void The_ai_gate_refuses_a_free_account_at_its_limit_and_lets_a_subscriber_through()
    {
        var store = SubscriptionStoreTests.New(out _);
        var entitlements = new SubscriptionEntitlements(store);
        long? signedIn = Seller;

        var usage = new AiUsageStore(Scratch("ai.db"));
        var gate = new AiQuotaGate(usage, UserScope.PerUser(() => signedIn), dailyLimit: 2,
                                   clock: () => Start, unlimited: entitlements.IsPro);

        gate.Reserve("value check");
        gate.Reserve("value check");
        Assert.Throws<AiQuotaExceededException>(() => gate.Reserve("value check"));

        // The same account, the same day, after RevenueCat says it has subscribed.
        RevenueCat.Apply(Event("INITIAL_PURCHASE", expires: Start.AddDays(7)), store, Known);
        gate.Reserve("value check");
        gate.Reserve("value check");
        Assert.False(gate.Status().Enforced);

        // And somebody else is still on the free allowance.
        signedIn = 43;
        gate.Reserve("value check");
        gate.Reserve("value check");
        Assert.Throws<AiQuotaExceededException>(() => gate.Reserve("value check"));
    }

    [Fact]
    public void The_ai_gate_closes_again_when_the_subscription_expires()
    {
        var store = SubscriptionStoreTests.New(out var clock);
        var entitlements = new SubscriptionEntitlements(store);
        var gate = new AiQuotaGate(new AiUsageStore(Scratch("ai.db")), UserScope.PerUser(() => Seller), dailyLimit: 1,
                                   clock: () => Start, unlimited: entitlements.IsPro);

        RevenueCat.Apply(Event("INITIAL_PURCHASE", expires: Start.AddDays(7)), store, Known);
        gate.Reserve("value check");
        gate.Reserve("value check");

        RevenueCat.Apply(Event("EXPIRATION", expires: Start.AddHours(1), at: Start.AddHours(1)), store, Known);
        clock.Now = Start.AddHours(2);

        Assert.Throws<AiQuotaExceededException>(() => gate.Reserve("value check"));
    }

    [Fact]
    public void The_live_lookup_cap_is_raised_for_a_subscriber_and_unchanged_for_everyone_else()
    {
        var store = SubscriptionStoreTests.New(out _);
        var entitlements = new SubscriptionEntitlements(store);
        long? signedIn = Seller;

        var budget = new LiveCompsBudget(new LiveCompsUsageStore(Scratch("comps.db")), UserScope.PerUser(() => signedIn),
                                         dailyLimit: 2, enabled: true, clock: () => Start,
                                         pro: entitlements.IsPro, proDailyLimit: 5);

        Assert.True(budget.TryReserve().Allowed);
        Assert.True(budget.TryReserve().Allowed);
        Assert.False(budget.TryReserve().Allowed);
        Assert.Equal(2, budget.Status().Limit);

        RevenueCat.Apply(Event("INITIAL_PURCHASE", expires: Start.AddDays(7)), store, Known);
        Assert.Equal(5, budget.Status().Limit);
        Assert.True(budget.TryReserve().Allowed);
        Assert.True(budget.TryReserve().Allowed);
        Assert.True(budget.TryReserve().Allowed);
        // Raised, not removed: the lookups are a paid, finite pool.
        Assert.False(budget.TryReserve().Allowed);

        signedIn = 43;
        Assert.Equal(2, budget.Status().Limit);
    }

    [Fact]
    public void Paying_never_makes_the_live_lookup_cap_smaller()
    {
        Assert.Equal(300, LiveComps.ProLimitFrom(Config(), 100));
        Assert.Equal(500, LiveComps.ProLimitFrom(Config((LiveComps.ProDailyLimitSetting, "500")), 100));
        Assert.Equal(100, LiveComps.ProLimitFrom(Config((LiveComps.ProDailyLimitSetting, "20")), 100));
        Assert.Equal(300, LiveComps.ProLimitFrom(Config((LiveComps.ProDailyLimitSetting, "not a number")), 100));
    }

    [Fact]
    public void A_budget_with_no_pro_hook_behaves_exactly_as_it_did_before()
    {
        // The desktop build: no subscriptions are registered, so the hook is null.
        var budget = new LiveCompsBudget(new LiveCompsUsageStore(Scratch("comps.db")), UserScope.Desktop,
                                         dailyLimit: 1, enabled: true, clock: () => Start);

        Assert.True(budget.TryReserve().Allowed);
        Assert.False(budget.TryReserve().Allowed);
        Assert.Equal(1, budget.DailyLimit);
    }

    // ── Plumbing ─────────────────────────────────────────────────────────────────────────────

    internal static long Ms(DateTimeOffset at) => at.ToUnixTimeMilliseconds();

    /// <summary>A RevenueCat webhook body in the shape RevenueCat sends, trimmed to what is read.</summary>
    internal static string Event(string type, DateTimeOffset expires, DateTimeOffset? at = null,
                                 string appUserId = "42", string entitlements = "[\"pro\"]", string extra = "")
    {
        var original = extra.Contains("original_app_user_id", StringComparison.Ordinal)
            ? "" : $"\"original_app_user_id\": {JsonSerializer.Serialize(appUserId)},";
        return $$"""
            {
              "api_version": "1.0",
              "event": {
                "id": "{{Guid.NewGuid():D}}",
                "type": "{{type}}",
                "app_user_id": {{JsonSerializer.Serialize(appUserId)}},
                {{original}}
                {{extra}}
                "entitlement_ids": {{entitlements}},
                "product_id": "3337",
                "period_type": "NORMAL",
                "store": "APP_STORE",
                "environment": "SANDBOX",
                "event_timestamp_ms": {{Ms(at ?? Start).ToString(CultureInfo.InvariantCulture)}},
                "purchased_at_ms": {{Ms(Start).ToString(CultureInfo.InvariantCulture)}},
                "expiration_at_ms": {{Ms(expires).ToString(CultureInfo.InvariantCulture)}}
              }
            }
            """;
    }

    private static IConfiguration Config(params (string Key, string Value)[] values) =>
        new ConfigurationBuilder()
            .AddInMemoryCollection(values.ToDictionary(v => v.Key, v => (string?)v.Value))
            .Build();

    private static string Scratch(string file)
    {
        var root = Path.Combine(Path.GetTempPath(), "ing-revenuecat-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        return Path.Combine(root, file);
    }

    /// <summary>RevenueCat's REST API, scripted. Counts how often it was asked.</summary>
    private sealed class FakeClient(bool configured = true)
        : RevenueCatClient(new ConfigurationBuilder().Build())
    {
        public RevenueCatEntitlement? Answer { get; set; }
        public bool Throws { get; set; }
        public int Calls;

        public override bool Configured => configured;

        public override Task<RevenueCatEntitlement?> ProEntitlementAsync(long userId, IReadOnlySet<string> proEntitlements,
                                                                         CancellationToken ct = default)
        {
            Interlocked.Increment(ref Calls);
            if (Throws) throw new HttpRequestException("RevenueCat is unreachable");
            return Task.FromResult(Answer);
        }
    }
}
