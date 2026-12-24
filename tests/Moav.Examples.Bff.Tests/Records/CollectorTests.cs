using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Time.Testing;
using Moav.Contracts.Errors;
using Moav.Contracts.History;
using Moav.Examples.Bff.Downstream;
using Moav.Examples.Bff.Records;
using Moav.Examples.Bff.Tests.Fakes;

namespace Moav.Examples.Bff.Tests.Records;

public sealed class CollectorTests : IDisposable
{
    private const string Gateway = "primary";

    private readonly string directory = Directory.CreateTempSubdirectory("moav-bff-store-").FullName;
    private readonly FakeTimeProvider time = new(FakeHistory.Start);
    private readonly FakeHistory history = FakeHistory.Create();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private string DatabasePath => Path.Combine(directory, "records.db");

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        Directory.Delete(directory, recursive: true);
    }

    private RecordStore Open() => new(DatabasePath);

    private Collector CollectorFor(RecordStore store) => new(Gateway, history.Client, store, time);

    [Fact]
    public async Task Stores_records_with_the_position_that_covers_them()
    {
        history.Committed = 3;
        var store = Open();
        var collector = CollectorFor(store);

        // The first cycle only takes the baseline: coverage starts where collection started.
        await collector.RunOnceAsync(Ct);
        Assert.Equal(0, store.Count(Gateway));
        time.Advance(TimeSpan.FromMinutes(1));
        history.Committed = 8;
        await collector.RunOnceAsync(Ct);

        Assert.Equal(5, store.Count(Gateway));
        Assert.Equal(new HistoryPosition("lineage-1", "8"), store.ReadCheckpoint(Gateway)!.Position);
        Assert.Equal(CollectionCoverage.Complete, store.Collection(Gateway).Coverage);
        var newest = store.Records(Gateway, null, 1).Single();
        Assert.Equal(8, newest.Value!.Value.GetInt32());
        Assert.Equal("count", newest.Unit);
    }

    [Fact]
    public async Task A_fault_before_commit_advances_neither_records_nor_checkpoint()
    {
        var store = Open();
        var collector = CollectorFor(store);
        await collector.RunOnceAsync(Ct);
        history.Committed = 2;
        store.BeforeCommit = () => throw new IOException("injected");

        await Assert.ThrowsAsync<IOException>(() => collector.RunOnceAsync(Ct));

        Assert.Equal(0, store.Count(Gateway));
        Assert.Equal("0", store.ReadCheckpoint(Gateway)!.Position.Token);
        store.BeforeCommit = null;
        await collector.RunOnceAsync(Ct);
        Assert.Equal(2, store.Count(Gateway));
        Assert.Equal("2", store.ReadCheckpoint(Gateway)!.Position.Token);
    }

    [Fact]
    public async Task Restart_and_overlapping_backfill_add_no_duplicates()
    {
        var first = Open();
        await CollectorFor(first).RunOnceAsync(Ct);
        history.Committed = 4;
        await CollectorFor(first).RunOnceAsync(Ct);
        var checkpoint = first.ReadCheckpoint(Gateway)!;
        SqliteConnection.ClearAllPools();

        var restarted = Open();
        // Rewind, as after restoring an older checkpoint: the next backfill overlaps everything already stored.
        restarted.Commit(Gateway, [], checkpoint with { Position = new("lineage-1", "1") }, []);
        history.Committed = 6;
        await CollectorFor(restarted).RunOnceAsync(Ct);

        Assert.Equal(6, restarted.Count(Gateway));
        Assert.Equal("6", restarted.ReadCheckpoint(Gateway)!.Position.Token);
    }

    [Theory]
    [InlineData(true, HistoryErrors.ExpiredCheckpoint)]
    [InlineData(false, HistoryErrors.ForeignCheckpoint)]
    public async Task An_unusable_position_shows_incomplete_coverage_and_restarts_from_a_new_baseline(bool expired, string reason)
    {
        var store = Open();
        var collector = CollectorFor(store);
        await collector.RunOnceAsync(Ct);
        history.Committed = 2;
        await collector.RunOnceAsync(Ct);

        history.Committed = 9;
        if (expired)
        {
            history.ExpiredThrough = 7;
        }
        else
        {
            history.Lineage = "lineage-2";
        }

        await collector.RunOnceAsync(Ct);

        var collection = store.Collection(Gateway);
        Assert.Equal(CollectionCoverage.Incomplete, collection.Coverage);
        Assert.Equal(reason, Assert.Single(collection.Gaps).Reason);
        Assert.Equal("9", store.ReadCheckpoint(Gateway)!.Position.Token);
        Assert.Equal(2, store.Count(Gateway));

        history.Committed = 10;
        await collector.RunOnceAsync(Ct);
        Assert.Equal(3, store.Count(Gateway));
        Assert.Equal(CollectionCoverage.Incomplete, Open().Collection(Gateway).Coverage);
    }

    [Fact]
    public async Task A_recorder_gap_shows_incomplete_coverage_once()
    {
        var store = Open();
        var collector = CollectorFor(store);
        await collector.RunOnceAsync(Ct);
        history.Committed = 2;
        time.Advance(TimeSpan.FromSeconds(2));
        await collector.RunOnceAsync(Ct);
        history.Committed = 5;
        var at = FakeHistory.Start.AddSeconds(3);
        time.Advance(TimeSpan.FromSeconds(4));
        history.Gaps.Add(new(new(at, at.AddSeconds(1)), "recordingOverflow", false, "3", null));

        await collector.RunOnceAsync(Ct);
        await collector.RunOnceAsync(Ct);

        var collection = store.Collection(Gateway);
        Assert.Equal(CollectionCoverage.Incomplete, collection.Coverage);
        Assert.Equal("recordingOverflow", Assert.Single(collection.Gaps).Reason);
    }

    [Fact]
    public async Task A_failed_commit_retries_the_gap_and_records_together()
    {
        var store = Open();
        var collector = CollectorFor(store);
        await collector.RunOnceAsync(Ct);
        history.Committed = 2;
        time.Advance(TimeSpan.FromSeconds(3));
        history.Gaps.Add(new(new(FakeHistory.Start, FakeHistory.Start.AddSeconds(1)), "loss", false, "1", null));
        store.BeforeCommit = () => throw new IOException("injected");

        await Assert.ThrowsAsync<IOException>(() => collector.RunOnceAsync(Ct));
        Assert.Empty(Open().Collection(Gateway).Gaps);
        Assert.Equal(0, Open().Count(Gateway));
        Assert.Equal("0", Open().ReadCheckpoint(Gateway)!.Position.Token);

        await CollectorFor(Open()).RunOnceAsync(Ct);
        var result = Open().Collection(Gateway);
        Assert.Equal("loss", Assert.Single(result.Gaps).Reason);
        Assert.Equal(2, result.RecordCount);
    }

    [Fact]
    public async Task Unknown_coverage_is_pending_and_rechecked_after_restart()
    {
        var collector = CollectorFor(Open());
        await collector.RunOnceAsync(Ct);
        time.Advance(TimeSpan.FromSeconds(5));
        history.Committed = 4;
        history.Uncertain = true;
        await collector.RunOnceAsync(Ct);
        Assert.Equal(CollectionCoverage.Pending, Open().Collection(Gateway).Coverage);

        history.Uncertain = false;
        history.Gaps.Add(new(new(FakeHistory.Start.AddSeconds(1), FakeHistory.Start.AddSeconds(2)), "loss", false, "1", null));
        await CollectorFor(Open()).RunOnceAsync(Ct);
        Assert.Equal("loss", Assert.Single(Open().Collection(Gateway).Gaps).Reason);
    }

    /// <summary>The store is the application's own: it refuses any other database, such as a gateway's history.</summary>
    [Fact]
    public void Refuses_a_database_it_does_not_own()
    {
        using (var foreign = new SqliteConnection($"Data Source={DatabasePath};Pooling=False"))
        {
            foreign.Open();
            using var command = foreign.CreateCommand();
            command.CommandText = "CREATE TABLE reports(position INTEGER)";
            command.ExecuteNonQuery();
        }

        var before = File.ReadAllBytes(DatabasePath);

        Assert.Throws<InvalidOperationException>(Open);

        SqliteConnection.ClearAllPools();
        Assert.Equal(before, File.ReadAllBytes(DatabasePath));
    }
}
