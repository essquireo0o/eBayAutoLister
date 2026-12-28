using ING_eBay_AutoLister.Services;
using Xunit;

namespace ING_eBay_AutoLister.Tests;

public sealed class LaunchListingQuotaTests : IDisposable
{
    private readonly string _directory = Directory.CreateTempSubdirectory("listing-quota-").FullName;
    private static readonly DateTimeOffset Today = new(2026, 12, 27, 16, 0, 0, TimeSpan.Zero);
    private LaunchListingQuota Open() => new(Path.Combine(_directory, "quota.sqlite3"));

    [Fact]
    public async Task Concurrent_requests_cannot_reserve_more_than_ten_for_one_account()
    {
        var quota = Open();
        var attempts = await Task.WhenAll(Enumerable.Range(0, 18).Select(_ =>
            Task.Run(() => quota.TryReserve(11, Today))));
        Assert.Equal(10, attempts.Count(id => id is not null));
        Assert.Equal(0, Open().Remaining(11, Today));
        Assert.Equal(10, Open().Remaining(12, Today));
        Assert.Equal(10, Open().Remaining(11, Today.AddDays(1)));
    }

    [Fact]
    public void Rejected_and_duplicate_publishes_release_slots_while_confirmed_publishes_remain_charged()
    {
        var quota = Open();
        var confirmed = Assert.IsType<string>(quota.TryReserve(11, Today));
        var duplicate = Assert.IsType<string>(quota.TryReserve(11, Today));
        var rejection = Assert.IsType<string>(quota.TryReserve(11, Today));
        quota.Confirm(confirmed, "11001");
        quota.Confirm(confirmed, "11001");
        quota.Confirm(duplicate, "11001");
        quota.Release(rejection);
        quota.Release(confirmed);
        Assert.Equal(9, Open().Remaining(11, Today));
    }

    [Fact]
    public void An_uncertain_publish_keeps_its_reservation_until_the_days_allowance_resets()
    {
        var quota = Open();
        var slot = Assert.IsType<string>(quota.TryReserve(11, Today));
        quota.Confirm(slot, "");
        Assert.Equal(9, Open().Remaining(11, Today));
        Assert.Equal(10, Open().Remaining(11, Today.AddDays(1)));
    }

    public void Dispose()
    {
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        Directory.Delete(_directory, recursive: true);
    }
}
