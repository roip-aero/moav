using Microsoft.Data.Sqlite;
using Moav.Infrastructure.Sqlite;

namespace Moav.Application.Tests.History.SqliteWriting;

public sealed class StorageTests : IDisposable
{
    private readonly DirectoryInfo directory = Directory.CreateTempSubdirectory();
    private string FileName => Path.Combine(directory.FullName, "history.db");
    private static CancellationToken Token => TestContext.Current.CancellationToken;
    public void Dispose() => directory.Delete(true);

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Unsupported_version_or_failed_migration_preserves_existing_tables(bool newer)
    {
        using var db = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = FileName, Pooling = false }.ToString());
        db.Open();
        using var command = db.CreateCommand();
        command.CommandText = "CREATE TABLE signals(value TEXT); INSERT INTO signals VALUES('sample');";
        command.ExecuteNonQuery();
        if (newer)
        {
            command.CommandText = "PRAGMA user_version=4";
            command.ExecuteNonQuery();
            Assert.Throws<NotSupportedException>(() => new SqliteHistoryStore(FileName));
        }
        else
        {
            Assert.Throws<SqliteException>(() => new SqliteHistoryStore(FileName));
        }
        command.CommandText = "SELECT value FROM signals";
        Assert.Equal("sample", command.ExecuteScalar());
        command.CommandText = "SELECT count(*) FROM sqlite_schema WHERE name='storage'";
        Assert.Equal(0L, command.ExecuteScalar());
        command.CommandText = "PRAGMA user_version";
        Assert.Equal(newer ? 4L : 0L, command.ExecuteScalar());
    }

    [Fact]
    public async Task Reopening_preserves_the_initial_boundary_and_separate_files_have_distinct_lineages()
    {
        using var store = new SqliteHistoryStore(FileName);
        var initial = await store.GetPositionAsync(Token);
        using var reopened = new SqliteHistoryStore(FileName);
        using var other = new SqliteHistoryStore(FileName + ".other");
        Assert.Equal(initial, await reopened.GetPositionAsync(Token));
        Assert.NotEqual(initial.Lineage, (await other.GetPositionAsync(Token)).Lineage);
    }
}
