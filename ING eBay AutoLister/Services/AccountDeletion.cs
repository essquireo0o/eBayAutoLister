using System.Globalization;
using Microsoft.Data.Sqlite;

namespace ING_eBay_AutoLister.Services;

public sealed record DeleteAccountRequest(string? Password);

/// <summary>What a deletion removed. Counts only, for the log and the tests.</summary>
public sealed record AccountDeletionResult(bool Deleted, int Tables, long Rows, int Folders);

/// <summary>
/// Removes a hosted account and everything stored under it.
/// </summary>
/// <remarks>
/// <para>
/// Apple requires an app that has accounts to let a person delete theirs from inside the app
/// (App Review guideline 5.1.1(v)), and a person who asks is owed the real thing: the rows go,
/// not a flag that hides them.
/// </para>
/// <para>
/// <b>Found, not listed.</b> Every table that holds a seller's data carries a <c>user_id</c>
/// column (see <see cref="UserOwnedTable"/>). The tables are read from the database at the moment
/// of deletion, so a table added next month is covered without anybody remembering to add it
/// here. It all happens in one transaction: an account is never left half deleted.
/// </para>
/// <para>
/// <b>What is not touched.</b> Shared caches that hold no account's data (sold comps, fee tables)
/// and the photo folders that are not per account. An Apple subscription is Apple's to cancel:
/// the app tells the person to cancel it first.
/// </para>
/// </remarks>
public sealed class AccountDeletion
{
    private readonly string _databasePath;
    private readonly IReadOnlyList<string> _perUserRoots;

    public AccountDeletion(ListingDatabase database) : this(database.DatabasePath,
    [
        Path.Combine(AppPaths.DataHome, "App_Data", "drafts"),
        Path.Combine(AppPaths.DataHome, "snapworth-captures"),
    ]) { }

    /// <param name="perUserRoots">Folders that hold one sub-folder per account, named by its id.</param>
    public AccountDeletion(string databasePath, IReadOnlyList<string> perUserRoots)
    {
        _databasePath = databasePath;
        _perUserRoots = perUserRoots;
    }

    public AccountDeletionResult Delete(long userId)
    {
        if (userId <= UserScope.DesktopOwner) return new(false, 0, 0, 0);

        var tables = 0;
        long rows = 0;
        using (var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = _databasePath }.ToString()))
        {
            connection.Open();
            using var transaction = connection.BeginTransaction();

            string? email = null;
            using (var find = connection.CreateCommand())
            {
                find.Transaction = transaction;
                find.CommandText = "SELECT email_normalized FROM users WHERE id = @id LIMIT 1;";
                find.Parameters.AddWithValue("@id", userId);
                email = find.ExecuteScalar() as string;
            }
            if (email is null) return new(false, 0, 0, 0);

            foreach (var table in UserTables(connection, transaction))
            {
                using var delete = connection.CreateCommand();
                delete.Transaction = transaction;
                // The name came from sqlite_master, not from a request. Quoted all the same.
                delete.CommandText = $"DELETE FROM \"{table.Replace("\"", "\"\"")}\" WHERE user_id = @id;";
                delete.Parameters.AddWithValue("@id", userId);
                var removed = delete.ExecuteNonQuery();
                if (removed > 0) { tables++; rows += removed; }
            }

            // Keyed by address, not id: the record of wrong passwords typed against this account.
            if (TableExists(connection, transaction, "sign_in_failures"))
            {
                using var failures = connection.CreateCommand();
                failures.Transaction = transaction;
                failures.CommandText = "DELETE FROM sign_in_failures WHERE email_normalized = @email;";
                failures.Parameters.AddWithValue("@email", email);
                rows += failures.ExecuteNonQuery();
            }

            using (var user = connection.CreateCommand())
            {
                user.Transaction = transaction;
                user.CommandText = "DELETE FROM users WHERE id = @id;";
                user.Parameters.AddWithValue("@id", userId);
                rows += user.ExecuteNonQuery();
                tables++;
            }
            transaction.Commit();
        }

        // After the commit: a file that will not delete must not bring the account back.
        var folders = 0;
        var name = userId.ToString(CultureInfo.InvariantCulture);
        foreach (var root in _perUserRoots)
        {
            var directory = Path.Combine(root, name);
            try
            {
                if (!Directory.Exists(directory)) continue;
                Directory.Delete(directory, recursive: true);
                folders++;
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
        return new(true, tables, rows, folders);
    }

    private static List<string> UserTables(SqliteConnection connection, SqliteTransaction transaction)
    {
        var names = new List<string>();
        using (var list = connection.CreateCommand())
        {
            list.Transaction = transaction;
            list.CommandText = "SELECT name FROM sqlite_master WHERE type = 'table' AND name NOT LIKE 'sqlite_%' AND name <> 'users';";
            using var reader = list.ExecuteReader();
            while (reader.Read()) names.Add(reader.GetString(0));
        }
        return names.Where(name =>
        {
            using var columns = connection.CreateCommand();
            columns.Transaction = transaction;
            columns.CommandText = "SELECT 1 FROM pragma_table_info(@table) WHERE name = 'user_id' LIMIT 1;";
            columns.Parameters.AddWithValue("@table", name);
            return columns.ExecuteScalar() is not null;
        }).ToList();
    }

    private static bool TableExists(SqliteConnection connection, SqliteTransaction transaction, string name)
    {
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "SELECT 1 FROM sqlite_master WHERE type = 'table' AND name = @name LIMIT 1;";
        command.Parameters.AddWithValue("@name", name);
        return command.ExecuteScalar() is not null;
    }
}
