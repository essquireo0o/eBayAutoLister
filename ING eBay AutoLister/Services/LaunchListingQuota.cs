using Microsoft.Data.Sqlite;

namespace ING_eBay_AutoLister.Services;

/// <summary>Hosted eBay publishes, recorded before the request leaves for eBay.</summary>
public sealed class LaunchListingQuota
{
    public const int DailyLimit = 10;
    public const string EnabledSetting = "Launch:Free";
    private readonly string _databasePath;

    public static bool IsEnabled(IConfiguration configuration) => configuration.GetValue<bool>(EnabledSetting);

    public LaunchListingQuota(ListingDatabase database) : this(database.DatabasePath) { }

    public LaunchListingQuota(string databasePath)
    {
        _databasePath = databasePath;
        using var connection = Open();
        using var command = connection.CreateCommand();
        command.CommandText = """
            CREATE TABLE IF NOT EXISTS launch_listing_slots (
                id TEXT PRIMARY KEY,
                user_id INTEGER NOT NULL,
                day TEXT NOT NULL,
                listing_id TEXT NULL
            );
            CREATE INDEX IF NOT EXISTS launch_listing_slots_user_day
                ON launch_listing_slots (user_id, day);
            CREATE UNIQUE INDEX IF NOT EXISTS launch_listing_slots_user_listing
                ON launch_listing_slots (user_id, listing_id) WHERE listing_id IS NOT NULL;
            """;
        command.ExecuteNonQuery();
    }

    public int Remaining(long userId, DateTimeOffset now)
    {
        using var connection = Open();
        using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT COUNT(*) FROM launch_listing_slots WHERE user_id = $user AND day = $day;
            """;
        command.Parameters.AddWithValue("$user", userId);
        command.Parameters.AddWithValue("$day", AiUsageStore.DayOf(now));
        return Math.Max(0, DailyLimit - Convert.ToInt32(command.ExecuteScalar()));
    }

    public string? TryReserve(long userId, DateTimeOffset now)
    {
        var id = Guid.NewGuid().ToString("N");
        using var connection = Open();
        using var transaction = connection.BeginTransaction(deferred: false);
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            INSERT INTO launch_listing_slots (id, user_id, day)
            SELECT $id, $user, $day
            WHERE (SELECT COUNT(*) FROM launch_listing_slots WHERE user_id = $user AND day = $day) < $limit;
            """;
        command.Parameters.AddWithValue("$id", id);
        command.Parameters.AddWithValue("$user", userId);
        command.Parameters.AddWithValue("$day", AiUsageStore.DayOf(now));
        command.Parameters.AddWithValue("$limit", DailyLimit);
        var reserved = command.ExecuteNonQuery() == 1;
        transaction.Commit();
        return reserved ? id : null;
    }

    public void Confirm(string id, string listingId)
    {
        if (string.IsNullOrWhiteSpace(listingId)) return; // Outcome uncertain, retain this day's slot.
        using var connection = Open();
        using var command = connection.CreateCommand();
        command.CommandText = """
            UPDATE OR IGNORE launch_listing_slots SET listing_id = $listing WHERE id = $id AND listing_id IS NULL;
            DELETE FROM launch_listing_slots WHERE id = $id AND listing_id IS NULL;
            """;
        command.Parameters.AddWithValue("$id", id);
        command.Parameters.AddWithValue("$listing", listingId);
        command.ExecuteNonQuery();
    }

    public void Release(string id)
    {
        using var connection = Open();
        using var command = connection.CreateCommand();
        command.CommandText = "DELETE FROM launch_listing_slots WHERE id = $id AND listing_id IS NULL;";
        command.Parameters.AddWithValue("$id", id);
        command.ExecuteNonQuery();
    }

    private SqliteConnection Open()
    {
        var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = _databasePath }.ToString());
        connection.Open();
        return connection;
    }
}
