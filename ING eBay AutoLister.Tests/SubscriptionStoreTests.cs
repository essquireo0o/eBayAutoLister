using ING_eBay_AutoLister.Services;

namespace ING_eBay_AutoLister.Tests;

/// <summary>
/// The subscriptions table on its own: what counts as Pro, and that a late event cannot undo a
/// newer one. The webhook that writes it is in <see cref="RevenueCatWebhookTests"/>.
/// </summary>
public class SubscriptionStoreTests
{
    private static readonly DateTimeOffset Start = new(2026, 12, 22, 12, 0, 0, TimeSpan.Zero);

    [Fact]
    public void Nobody_is_pro_until_revenuecat_says_so()
    {
        var store = New(out _);

        Assert.False(store.IsPro(7));
        Assert.Null(store.Find(7));
        Assert.Equal(0, store.CountRows());
    }

    [Theory]
    [InlineData(SubscriptionStatus.Active)]
    [InlineData(SubscriptionStatus.Cancelled)]
    [InlineData(SubscriptionStatus.BillingIssue)]
    public void A_paid_period_that_has_not_ended_is_pro_whatever_its_renewal_state(string status)
    {
        var store = New(out _);

        store.Upsert(7, status, "3337", "pro", Start.AddDays(7), "TEST", Start);

        Assert.True(store.IsPro(7));
    }

    [Fact]
    public void Expired_is_never_pro_even_with_a_date_in_the_future()
    {
        var store = New(out _);

        store.Upsert(7, SubscriptionStatus.Expired, "3337", "pro", Start.AddDays(7), "EXPIRATION", Start);

        Assert.False(store.IsPro(7));
    }

    [Fact]
    public void Pro_ends_at_the_period_end_and_not_a_second_before()
    {
        var store = New(out var clock);
        store.Upsert(7, SubscriptionStatus.Active, "3337", "pro", Start.AddDays(7), "INITIAL_PURCHASE", Start);

        clock.Now = Start.AddDays(7).AddSeconds(-1);
        Assert.True(store.IsPro(7));

        // "> now", not ">=": at the stated end the period is over.
        clock.Now = Start.AddDays(7);
        Assert.False(store.IsPro(7));
    }

    [Fact]
    public void A_row_with_no_period_end_is_not_pro()
    {
        var store = New(out _);

        store.Upsert(7, SubscriptionStatus.Active, "3337", "pro", null, "INITIAL_PURCHASE", Start);

        Assert.False(store.IsPro(7));
    }

    [Fact]
    public void Pro_belongs_to_one_account_only()
    {
        var store = New(out _);

        store.Upsert(7, SubscriptionStatus.Active, "3337", "pro", Start.AddDays(7), "INITIAL_PURCHASE", Start);

        Assert.True(store.IsPro(7));
        Assert.False(store.IsPro(8));
    }

    [Fact]
    public void One_row_per_account_holding_the_latest_state()
    {
        var store = New(out _);

        store.Upsert(7, SubscriptionStatus.Active, "3337", "pro", Start.AddDays(7), "INITIAL_PURCHASE", Start);
        store.Upsert(7, SubscriptionStatus.Active, "33377", "pro", Start.AddDays(30), "PRODUCT_CHANGE", Start.AddHours(1), "PRODUCTION");

        var row = store.Find(7)!;
        Assert.Equal(1, store.CountRows());
        Assert.Equal("33377", row.ProductId);
        Assert.Equal("PRODUCT_CHANGE", row.LastEventType);
        Assert.Equal(Start.AddDays(30), row.CurrentPeriodEnd);
        Assert.Equal("PRODUCTION", row.Environment);
    }

    [Fact]
    public void An_event_older_than_the_row_is_refused_and_changes_nothing()
    {
        // RevenueCat retries and does not promise order. The renewal that was delayed must not
        // hand Pro back after the expiration that followed it.
        var store = New(out _);
        store.Upsert(7, SubscriptionStatus.Expired, "3337", "pro", Start, "EXPIRATION", Start.AddHours(2));

        var written = store.Upsert(7, SubscriptionStatus.Active, "3337", "pro", Start.AddDays(7), "RENEWAL", Start.AddHours(1));

        Assert.False(written);
        Assert.Equal(SubscriptionStatus.Expired, store.Find(7)!.Status);
        Assert.False(store.IsPro(7));
    }

    [Fact]
    public void An_update_that_names_no_period_end_keeps_the_one_already_held()
    {
        var store = New(out _);
        store.Upsert(7, SubscriptionStatus.Active, "3337", "pro", Start.AddDays(7), "INITIAL_PURCHASE", Start);

        store.Upsert(7, SubscriptionStatus.Cancelled, null, null, null, "CANCELLATION", Start.AddHours(1));

        var row = store.Find(7)!;
        Assert.Equal(SubscriptionStatus.Cancelled, row.Status);
        Assert.Equal(Start.AddDays(7), row.CurrentPeriodEnd);
        Assert.Equal("3337", row.ProductId);
        Assert.Equal("pro", row.Entitlement);
    }

    [Fact]
    public void The_table_survives_being_reopened()
    {
        var root = Path.Combine(Path.GetTempPath(), "ing-subscription-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        var path = Path.Combine(root, "subs.db");

        new SubscriptionStore(path, () => Start).Upsert(7, SubscriptionStatus.Active, "3737", "pro", Start.AddYears(1), "INITIAL_PURCHASE", Start);

        Assert.True(new SubscriptionStore(path, () => Start).IsPro(7));
    }

    internal sealed class TestClock
    {
        public DateTimeOffset Now { get; set; } = Start;
    }

    internal static SubscriptionStore New(out TestClock clock)
    {
        var root = Path.Combine(Path.GetTempPath(), "ing-subscription-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);

        var theClock = new TestClock();
        clock = theClock;
        return new SubscriptionStore(Path.Combine(root, "subs.db"), () => theClock.Now);
    }
}
