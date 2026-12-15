using Microsoft.Extensions.Configuration;
using ING_eBay_AutoLister.Services;

namespace ING_eBay_AutoLister.Tests;

public class ProStoreTests : IDisposable
{
    private readonly string _db = Path.Combine(Path.GetTempPath(), $"pro-{Guid.NewGuid():N}.db");
    private static readonly DateTimeOffset Now = new(2026, 12, 15, 12, 0, 0, TimeSpan.Zero);

    public void Dispose() { Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools(); try { File.Delete(_db); } catch { } }

    [Fact]
    public void Nobody_is_pro_until_a_payment_is_recorded()
    {
        var store = new ProStore(_db);
        Assert.False(store.IsActive(7));
        Assert.Null(store.ActiveUntil(7, Now));
    }

    [Fact]
    public void A_payment_gives_exactly_one_year_and_a_refreshed_return_page_cannot_add_another()
    {
        var store = new ProStore(_db);
        var first  = store.Record(7, "ORDER-1", "149.00", "USD", Now);
        var again  = store.Record(7, "ORDER-1", "149.00", "USD", Now.AddMinutes(1));

        Assert.Equal(Now.AddYears(1), first);
        Assert.Equal(first, again);
        Assert.Equal(first, store.ActiveUntil(7, Now));
    }

    [Fact]
    public void Buying_again_while_pro_stacks_a_year_on_the_end()
    {
        var store = new ProStore(_db);
        store.Record(7, "ORDER-1", "149.00", "USD", Now);
        var second = store.Record(7, "ORDER-2", "149.00", "USD", Now.AddDays(30));

        Assert.Equal(Now.AddYears(2), second);
    }

    [Fact]
    public void Pro_ends_and_belongs_to_one_account_only()
    {
        var store = new ProStore(_db);
        store.Record(7, "ORDER-1", "149.00", "USD", Now);

        Assert.Null(store.ActiveUntil(7, Now.AddYears(1).AddSeconds(1)));
        Assert.Null(store.ActiveUntil(8, Now));
    }

    [Fact]
    public void A_refunded_purchase_ends_pro_but_not_a_second_one_that_is_still_paid()
    {
        var store = new ProStore(_db);
        store.Record(7, "ORDER-1", "149.00", "USD", Now, captureId: "CAP-1");
        store.Record(7, "ORDER-2", "149.00", "USD", Now.AddDays(30), captureId: "CAP-2");
        Assert.Equal(2, store.OpenCaptures(Now.AddDays(31)).Count);

        Assert.True(store.Revoke("ORDER-2", Now.AddDays(32)));
        Assert.False(store.Revoke("ORDER-2", Now.AddDays(33)));              // already ended
        Assert.Equal(Now.AddYears(1), store.ActiveUntil(7, Now.AddDays(34))); // the first still runs

        store.Revoke("ORDER-1", Now.AddDays(35));
        Assert.Null(store.ActiveUntil(7, Now.AddDays(36)));
        Assert.Empty(store.OpenCaptures(Now.AddDays(36)));
    }

    [Fact]
    public void The_price_is_149_unless_configured_and_a_typo_cannot_make_it_free()
    {
        string P(string? v) => Pro.PriceFrom(new Microsoft.Extensions.Configuration.ConfigurationBuilder()
            .AddInMemoryCollection(v is null ? [] : new Dictionary<string, string?> { ["Pro:PriceUsd"] = v }).Build());

        Assert.Equal("149.00", P(null));
        Assert.Equal("99.00", P("99"));
        Assert.Equal("149.00", P("abc"));
        Assert.Equal("149.00", P("0"));
        Assert.Equal("149.00", P("-5"));
    }
}
