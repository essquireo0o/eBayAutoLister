using System.Globalization;
using Microsoft.Data.Sqlite;

namespace ING_eBay_AutoLister.Services;

/// <summary>
/// One account's Apple subscription as the server last heard it from RevenueCat.
/// </summary>
/// <param name="Status">One of <see cref="SubscriptionStatus"/>'s four values.</param>
/// <param name="CurrentPeriodEnd">When the paid (or grace) period ends, UTC. Null when RevenueCat never said.</param>
/// <param name="EventAt">RevenueCat's own timestamp on the event this row came from, so a late one cannot overwrite a newer one.</param>
public sealed record SubscriptionRecord(
    long UserId, string Status, string ProductId, string Entitlement,
    DateTimeOffset? CurrentPeriodEnd, DateTimeOffset UpdatedAt,
    string LastEventType, DateTimeOffset? EventAt, string Environment);

/// <summary>The four states a subscription row can be in. Text, because that is what the table and the app read.</summary>
public static class SubscriptionStatus
{
    /// <summary>Paid and renewing.</summary>
    public const string Active = "active";

    /// <summary>The buyer turned renewal off. Still paid for until the period ends.</summary>
    public const string Cancelled = "cancelled";

    /// <summary>Apple could not take the renewal. Still Pro until the period (or grace period) ends.</summary>
    public const string BillingIssue = "billing_issue";

    /// <summary>Over. Never Pro, whatever the period end says.</summary>
    public const string Expired = "expired";

    /// <summary>The states that are Pro while the period is still running.</summary>
    public static bool CanBePro(string? status) =>
        status is Active or Cancelled or BillingIssue;
}

/// <summary>
/// Who has a running Snapraisal Pro subscription, one row per account, written only by the
/// header-verified RevenueCat webhook and the server's own call to RevenueCat's REST API.
/// </summary>
/// <remarks>
/// <para>
/// Nothing a client sends reaches this table. The app tells RevenueCat who the buyer is (its
/// appUserID is the ING account id), Apple tells RevenueCat what was paid, and RevenueCat tells
/// this server — so "is this account Pro" is answered from what the store said, never from a flag
/// the phone holds. A patched app can lie to itself; it cannot write a row here.
/// </para>
/// <para>
/// One row per account rather than a history: the question asked on every request is "Pro, now?",
/// and that is the latest state plus one date. RevenueCat keeps the history.
/// </para>
/// <para>
/// Same database file as the users and sessions tables, for the same reason they share it: one
/// file to back up, and a Pro flag that disappeared on every deploy would be a refund request.
/// </para>
/// </remarks>
public sealed class SubscriptionStore
{
    private readonly string _databasePath;
    private readonly Func<DateTimeOffset> _clock;
    private readonly object _gate = new();

    public SubscriptionStore(ListingDatabase database) : this(database.DatabasePath) { }

    /// <param name="clock">Overridable so a test can watch a period run out without waiting a week.</param>
    public SubscriptionStore(string databasePath, Func<DateTimeOffset>? clock = null)
    {
        _databasePath = databasePath;
        _clock        = clock ?? (() => DateTimeOffset.UtcNow);
        Initialize();
    }

    /// <summary>Now, by this store's clock.</summary>
    public DateTimeOffset Now => _clock();

    /// <summary>The row for an account, or null when RevenueCat has never mentioned it.</summary>
    public SubscriptionRecord? Find(long userId)
    {
        using var connection = OpenConnection();
        using var select = connection.CreateCommand();
        select.CommandText = """
            SELECT user_id, status, product_id, entitlement, current_period_end, updated_at,
                   last_event_type, event_at, environment
            FROM subscriptions WHERE user_id = @user_id LIMIT 1;
            """;
        select.Parameters.AddWithValue("@user_id", userId);

        using var reader = select.ExecuteReader();
        if (!reader.Read()) return null;

        return new SubscriptionRecord(
            reader.GetInt64(0),
            reader.GetString(1),
            reader.GetString(2),
            reader.GetString(3),
            reader.IsDBNull(4) ? null : Parse(reader.GetString(4)),
            Parse(reader.GetString(5)),
            reader.GetString(6),
            reader.IsDBNull(7) ? null : Parse(reader.GetString(7)),
            reader.GetString(8));
    }

    /// <summary>
    /// Whether this account is Pro right now: a status that can still be Pro AND a period end that
    /// has not passed. Both halves, always — a cancelled or billing-issue subscription is paid for
    /// until its date, and an "active" row whose date has gone is a renewal nobody confirmed.
    /// </summary>
    public bool IsPro(long userId) => IsPro(Find(userId), _clock());

    /// <summary>The same rule over a row already in hand.</summary>
    public static bool IsPro(SubscriptionRecord? row, DateTimeOffset now) =>
        row is not null
        && SubscriptionStatus.CanBePro(row.Status)
        && row.CurrentPeriodEnd is { } end
        && end > now;

    /// <summary>
    /// Writes the latest state for an account. Returns false, and writes nothing, when the row
    /// already reflects a NEWER event — RevenueCat retries and does not promise order, and a
    /// delayed RENEWAL arriving after the EXPIRATION that followed it must not hand Pro back.
    /// </summary>
    /// <param name="periodEnd">Null keeps whatever end date the row already has.</param>
    /// <param name="eventAt">RevenueCat's timestamp for the event. Null is treated as "now".</param>
    public bool Upsert(long userId, string status, string? productId, string? entitlement,
                       DateTimeOffset? periodEnd, string eventType, DateTimeOffset? eventAt,
                       string? environment = null)
    {
        var now = _clock();
        var at  = eventAt ?? now;

        lock (_gate)
        {
            var existing = Find(userId);
            if (existing?.EventAt is { } seen && at < seen) return false;

            using var connection = OpenConnection();
            using var upsert = connection.CreateCommand();
            upsert.CommandText = """
                INSERT INTO subscriptions (user_id, status, product_id, entitlement, current_period_end,
                                           updated_at, last_event_type, event_at, environment)
                VALUES (@user_id, @status, @product_id, @entitlement, @period_end,
                        @updated_at, @event_type, @event_at, @environment)
                ON CONFLICT(user_id) DO UPDATE SET
                    status             = excluded.status,
                    product_id         = excluded.product_id,
                    entitlement        = excluded.entitlement,
                    current_period_end = excluded.current_period_end,
                    updated_at         = excluded.updated_at,
                    last_event_type    = excluded.last_event_type,
                    event_at           = excluded.event_at,
                    environment        = excluded.environment;
                """;
            upsert.Parameters.AddWithValue("@user_id", userId);
            upsert.Parameters.AddWithValue("@status", status);
            upsert.Parameters.AddWithValue("@product_id", Keep(productId, existing?.ProductId));
            upsert.Parameters.AddWithValue("@entitlement", Keep(entitlement, existing?.Entitlement));
            upsert.Parameters.AddWithValue("@period_end",
                (periodEnd ?? existing?.CurrentPeriodEnd) is { } end ? Stamp(end) : DBNull.Value);
            upsert.Parameters.AddWithValue("@updated_at", Stamp(now));
            upsert.Parameters.AddWithValue("@event_type", eventType);
            upsert.Parameters.AddWithValue("@event_at", Stamp(at));
            upsert.Parameters.AddWithValue("@environment", Keep(environment, existing?.Environment));
            upsert.ExecuteNonQuery();
            return true;
        }
    }

    /// <summary>How many rows are held. For the owner and for tests.</summary>
    public int CountRows()
    {
        using var connection = OpenConnection();
        using var count = connection.CreateCommand();
        count.CommandText = "SELECT COUNT(*) FROM subscriptions;";
        return Convert.ToInt32(count.ExecuteScalar(), CultureInfo.InvariantCulture);
    }

    private static string Keep(string? incoming, string? existing) =>
        !string.IsNullOrWhiteSpace(incoming) ? incoming.Trim() : existing ?? "";

    /// <summary>UTC always, round-trip format: the same convention as the sessions table.</summary>
    private static string Stamp(DateTimeOffset at) => at.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture);

    private static DateTimeOffset Parse(string text) =>
        DateTimeOffset.Parse(text, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind);

    private void Initialize()
    {
        var folder = Path.GetDirectoryName(_databasePath);
        if (!string.IsNullOrEmpty(folder)) Directory.CreateDirectory(folder);

        using var connection = OpenConnection();
        using var create = connection.CreateCommand();
        create.CommandText = """
            CREATE TABLE IF NOT EXISTS subscriptions (
                user_id            INTEGER PRIMARY KEY,
                status             TEXT NOT NULL,
                product_id         TEXT NOT NULL DEFAULT '',
                entitlement        TEXT NOT NULL DEFAULT '',
                current_period_end TEXT NULL,
                updated_at         TEXT NOT NULL,
                last_event_type    TEXT NOT NULL DEFAULT '',
                event_at           TEXT NULL,
                environment        TEXT NOT NULL DEFAULT ''
            );
            """;
        create.ExecuteNonQuery();
    }

    private SqliteConnection OpenConnection()
    {
        var connection = new SqliteConnection(
            new SqliteConnectionStringBuilder { DataSource = _databasePath }.ToString());
        connection.Open();
        return connection;
    }
}
