using System.Globalization;
using Moav.Application.History.Models;
using Moav.Infrastructure.Sqlite;

namespace Moav.Application.Tests.Recovery;

/// <summary>REL-01, COV-01: a killed process leaves no partial transaction, honest coverage and a database that restarts.</summary>
public sealed class ProcessKillTests : IDisposable
{
    private readonly DirectoryInfo directory = Directory.CreateTempSubdirectory();
    private string Database => Path.Combine(directory.FullName, "history.db");
    private static CancellationToken Token => TestContext.Current.CancellationToken;
    private static DateTimeOffset Start => CrashChild.Start;

    public void Dispose() => directory.Delete(true);

    [Theory]
    [InlineData("write-Parent")]
    [InlineData("write-Child")]
    [InlineData("write-Boundary")]
    public async Task A_kill_inside_a_history_transaction_leaves_no_partial_batch(string point)
    {
        await CrashChild.KillAtAsync(point, Database, Token);

        using var store = new SqliteHistoryStore(Database);
        AssertSound(store);
        const int committed = CrashChild.CommittedReports;
        Assert.Equal(committed, Count(store, "reports"));
        Assert.Equal(2 * committed, Count(store, "signals"));
        Assert.Equal(committed, Count(store, "identities"));
        Assert.Equal(1, Count(store, "batches"));
        var position = await store.GetPositionAsync(Token);
        Assert.Equal(committed.ToString(CultureInfo.InvariantCulture), position.Token);
        Assert.Equal(ParentStatus.Unknown, (await store.LookupParentAsync("crashed-1", Token)).Status);
        await AssertCoverageEndsAtCheckpointAsync(store);

        // Restart: a new recorder session starts and the same batch, with the same references, commits whole.
        await store.SaveCatalogAsync(CrashChild.Catalog("rev-1"), Token);
        await store.RecordLifecycleAsync(new("gateway-restarted", RecorderEvent.Started, Start.AddMinutes(1)), Token);
        await store.WriteBatchAsync(CrashChild.Rows("crashed", CrashChild.CrashedReports, Start.AddSeconds(1)), Token);
        Assert.Equal(committed + CrashChild.CrashedReports, Count(store, "reports"));
        Assert.Equal(2 * (committed + CrashChild.CrashedReports), Count(store, "signals"));
        // Retrying does not invent continuity for the interval the dead process never checkpointed.
        await AssertCoverageEndsAtCheckpointAsync(store);
    }

    [Fact]
    public async Task A_kill_after_commit_keeps_the_whole_batch_without_claiming_coverage()
    {
        await CrashChild.KillAtAsync("write-committed", Database, Token);

        using var store = new SqliteHistoryStore(Database);
        AssertSound(store);
        const int all = CrashChild.CommittedReports + CrashChild.CrashedReports;
        Assert.Equal(all, Count(store, "reports"));
        Assert.Equal(2 * all, Count(store, "signals"));
        Assert.Equal(all.ToString(CultureInfo.InvariantCulture), (await store.GetPositionAsync(Token)).Token);
        await AssertCoverageEndsAtCheckpointAsync(store);
    }

    [Fact]
    public async Task A_kill_inside_retention_removes_nothing_and_a_rerun_accounts_for_every_report()
    {
        using (var seed = new SqliteHistoryStore(Database))
        {
            await seed.SaveCatalogAsync(CrashChild.Catalog("rev-1"), Token);
            await seed.WriteBatchAsync(CrashChild.Rows("expired", CrashChild.ExpiredReports, Start.AddHours(-1)), Token);
            await seed.WriteBatchAsync(CrashChild.Rows("kept", CrashChild.CommittedReports, Start.AddSeconds(1)), Token);
        }

        await CrashChild.KillAtAsync("retention", Database, Token);

        using var store = new SqliteHistoryStore(Database);
        AssertSound(store);
        const int all = CrashChild.ExpiredReports + CrashChild.CommittedReports;
        Assert.Equal(all, Count(store, "reports"));
        Assert.Equal(2 * all, Count(store, "signals"));
        Assert.Equal(0, Count(store, "gaps"));
        Assert.Equal(0, Count(store, "expired"));
        Assert.Equal(0, await store.GetRetentionGenerationAsync(Token));

        var result = await store.ApplyRetentionAsync(new(Start), Token);

        Assert.Equal(CrashChild.ExpiredReports, result.Removed);
        Assert.False(result.HasMore);
        Assert.Equal(CrashChild.CommittedReports, Count(store, "reports"));
        Assert.Equal(2 * CrashChild.CommittedReports, Count(store, "signals"));
        var coverage = await store.GetCoverageAsync(new(Start.AddHours(-2), Start), Token);
        Assert.Equal(CoverageStatus.Partial, coverage.Status);
        var gap = Assert.Single(coverage.Gaps);
        Assert.Equal(("retention", (long?)CrashChild.ExpiredReports), (gap.Reason, gap.LostCount));
        AssertSound(store);
    }

    [Fact]
    public async Task A_kill_during_first_catalog_initialization_leaves_an_empty_database_that_initializes()
    {
        await CrashChild.KillAtAsync("catalog-first", Database, Token);

        using var store = new SqliteHistoryStore(Database);
        AssertSound(store);
        Assert.Equal(0, Count(store, "catalogs"));
        Assert.Null(ActiveRevision(store));

        await store.SaveCatalogAsync(CrashChild.Catalog("rev-1"), Token);
        Assert.Equal("rev-1", ActiveRevision(store));
        Assert.Equal(2, (await store.GetCatalogAsync("rev-1", Token))!.Signals.Count);
    }

    [Fact]
    public async Task A_kill_during_a_catalog_change_keeps_the_previous_revision_active()
    {
        using (var seed = new SqliteHistoryStore(Database))
        {
            await seed.SaveCatalogAsync(CrashChild.Catalog("rev-1"), Token);
            await seed.WriteBatchAsync(CrashChild.Rows("kept", CrashChild.CommittedReports, Start), Token);
        }

        await CrashChild.KillAtAsync("catalog-change", Database, Token);

        using var store = new SqliteHistoryStore(Database);
        AssertSound(store);
        Assert.Equal("rev-1", ActiveRevision(store));
        Assert.Equal(1, Count(store, "catalogs"));
        Assert.Null(await store.GetCatalogAsync("rev-2", Token));
        Assert.Equal(CrashChild.CommittedReports, Count(store, "reports"));

        await store.SaveCatalogAsync(CrashChild.Catalog("rev-2"), Token);
        Assert.Equal("rev-2", ActiveRevision(store));
        Assert.Equal(2, Count(store, "catalogs"));
    }

    private static async Task AssertCoverageEndsAtCheckpointAsync(SqliteHistoryStore store)
    {
        var checkpointed = await store.GetCoverageAsync(new(Start, Start.AddSeconds(1)), Token);
        Assert.Equal(CoverageStatus.Complete, checkpointed.Status);
        var after = await store.GetCoverageAsync(new(Start.AddSeconds(1), Start.AddSeconds(10)), Token);
        Assert.Equal(CoverageStatus.Unknown, after.Status);
    }

    private static void AssertSound(SqliteHistoryStore store)
    {
        Assert.Equal("ok", Scalar(store, "PRAGMA integrity_check"));
        Assert.Null(Scalar(store, "PRAGMA foreign_key_check"));
    }

    // Table names are literals from the tests above.
    private static long Count(SqliteHistoryStore store, string table) => (long)Scalar(store, $"SELECT count(*) FROM {table}")!;

    private static string? ActiveRevision(SqliteHistoryStore store) => Scalar(store, "SELECT active_revision FROM storage") as string;

    private static object? Scalar(SqliteHistoryStore store, string sql)
    {
        using var db = store.OpenReader();
        using var command = db.CreateCommand();
        command.CommandText = sql;
        return command.ExecuteScalar();
    }
}
