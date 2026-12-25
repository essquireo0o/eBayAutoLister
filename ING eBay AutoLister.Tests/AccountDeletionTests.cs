using ING_eBay_AutoLister.Services;
using Microsoft.Data.Sqlite;

namespace ING_eBay_AutoLister.Tests;

/// <summary>Deleting an account removes that account's records and nobody else's.</summary>
public class AccountDeletionTests : IDisposable
{
    private readonly string _folder = Path.Combine(Path.GetTempPath(), "ing-account-deletion-tests", Guid.NewGuid().ToString("N"));
    private readonly string _databasePath;
    private readonly UserStore _users;
    private readonly AccountDeletion _deletion;

    public AccountDeletionTests()
    {
        Directory.CreateDirectory(_folder);
        _databasePath = Path.Combine(_folder, "users.db");
        _users = new UserStore(_databasePath);
        _deletion = new AccountDeletion(_databasePath, [Path.Combine(_folder, "drafts"), Path.Combine(_folder, "captures")]);
        Run("""
            CREATE TABLE flips (id INTEGER PRIMARY KEY, user_id INTEGER NOT NULL, title TEXT);
            CREATE TABLE sessions (id TEXT PRIMARY KEY, user_id INTEGER NOT NULL);
            CREATE TABLE shared_cache (id INTEGER PRIMARY KEY, note TEXT);
            CREATE TABLE sign_in_failures (email_normalized TEXT PRIMARY KEY, failures INTEGER);
            """);
    }

    [Fact]
    public void Everything_under_the_account_goes_and_the_other_account_keeps_all_of_theirs()
    {
        var leaving = _users.Create("leaving@example.com", "correct-horse-battery-staple", "Lee").User!;
        var staying = _users.Create("staying@example.com", "another-long-password-here", "Sam").User!;
        Run($"""
            INSERT INTO flips (user_id, title) VALUES ({leaving.Id}, 'a'), ({leaving.Id}, 'b'), ({staying.Id}, 'c');
            INSERT INTO sessions (id, user_id) VALUES ('s1', {leaving.Id}), ('s2', {staying.Id});
            INSERT INTO shared_cache (note) VALUES ('kept');
            INSERT INTO sign_in_failures VALUES ('leaving@example.com', 2), ('staying@example.com', 1);
            """);
        var mine = Directory.CreateDirectory(Path.Combine(_folder, "drafts", leaving.Id.ToString())).FullName;
        File.WriteAllText(Path.Combine(mine, "draft.json"), "{}");
        var theirs = Directory.CreateDirectory(Path.Combine(_folder, "drafts", staying.Id.ToString())).FullName;

        var result = _deletion.Delete(leaving.Id);

        Assert.True(result.Deleted);
        Assert.Equal(1, result.Folders);
        Assert.Null(_users.Find(leaving.Id));
        Assert.Null(_users.Verify("leaving@example.com", "correct-horse-battery-staple"));
        Assert.Equal(0L, Count($"SELECT COUNT(*) FROM flips WHERE user_id = {leaving.Id}"));
        Assert.Equal(0L, Count($"SELECT COUNT(*) FROM sessions WHERE user_id = {leaving.Id}"));
        Assert.Equal(0L, Count("SELECT COUNT(*) FROM sign_in_failures WHERE email_normalized = 'leaving@example.com'"));
        Assert.False(Directory.Exists(mine));

        Assert.NotNull(_users.Verify("staying@example.com", "another-long-password-here"));
        Assert.Equal(1L, Count($"SELECT COUNT(*) FROM flips WHERE user_id = {staying.Id}"));
        Assert.Equal(1L, Count($"SELECT COUNT(*) FROM sessions WHERE user_id = {staying.Id}"));
        Assert.Equal(1L, Count("SELECT COUNT(*) FROM sign_in_failures"));
        Assert.Equal(1L, Count("SELECT COUNT(*) FROM shared_cache"));
        Assert.True(Directory.Exists(theirs));
    }

    [Fact]
    public void An_account_that_is_not_there_and_the_desktop_owner_delete_nothing()
    {
        var staying = _users.Create("staying@example.com", "another-long-password-here", "Sam").User!;
        Run($"INSERT INTO flips (user_id, title) VALUES (0, 'desktop'), ({staying.Id}, 'c');");

        Assert.False(_deletion.Delete(987654).Deleted);
        Assert.False(_deletion.Delete(UserScope.DesktopOwner).Deleted);
        Assert.False(_deletion.Delete(-3).Deleted);
        Assert.Equal(2L, Count("SELECT COUNT(*) FROM flips"));
        Assert.NotNull(_users.Find(staying.Id));
    }

    private void Run(string sql)
    {
        using var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = _databasePath }.ToString());
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        command.ExecuteNonQuery();
    }

    private long Count(string sql)
    {
        using var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = _databasePath }.ToString());
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        return (long)command.ExecuteScalar()!;
    }

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        try { Directory.Delete(_folder, recursive: true); } catch (IOException) { }
    }
}
