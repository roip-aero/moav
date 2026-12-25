using System.Collections.Immutable;
using System.Globalization;
using Moav.Application.History.Contracts;
using Moav.Application.History.Models;
using Moav.Application.History.Recording;
using Moav.Application.Ingestion;
using Moav.Infrastructure.Sqlite;

namespace Moav.Application.Tests.History.Recording;

/// <summary>Loss evidence: how it is merged, when it is stored and what stays uncertain until then.</summary>
public sealed class RecorderEvidenceTests : IDisposable
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;
    private static DateTimeOffset At(int second) => TestFixture.Start.AddSeconds(second);
    private static ReceiptInterval Between(int from, int to) => new(At(from), At(to));
    private readonly TestFixture fixture = new();
    private IngestionProcessor? processor;
    private readonly string path = Path.Combine(Path.GetTempPath(), $"moav-evidence-{Guid.NewGuid():N}.db");

    public void Dispose()
    {
        foreach (var file in new[] { path, path + "-wal", path + "-shm" })
        {
            File.Delete(file);
        }
    }

    // Each report is received at its own second, and the clock stands there when it is offered.
    private void Record(HistoryRecorder recorder, int second)
    {
        if (At(second) > fixture.Time.GetUtcNow())
        {
            fixture.Time.SetUtcNow(At(second));
        }
        processor ??= new IngestionProcessor(fixture.Catalog, fixture.Live, fixture.Time, fixture.Options,
            fixture.Diagnostics, "gw", recorder: recorder);
        Assert.True(processor.Process(new AdmittedReport(TestFixture.Make("unit-a", second, At(second)), At(second))).Accepted);
    }

    private static async Task Until(Func<bool> condition)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(Token);
        timeout.CancelAfter(TimeSpan.FromSeconds(10));
        while (!condition())
        {
            timeout.Token.ThrowIfCancellationRequested();
            await Task.Yield();
        }
    }

    [Fact]
    public async Task Consecutive_evictions_are_one_counted_gap_that_never_covers_a_committed_report()
    {
        var writer = new Writer();
        await using var recorder = new HistoryRecorder(writer, fixture.Time, new(Capacity: 2, BatchSize: 1));
        Record(recorder, 0);
        await writer.Entered.Task.WaitAsync(Token);
        for (var second = 1; second <= 20; second++)
        {
            Record(recorder, second);
        }
        writer.Release.SetResult();
        await recorder.CompleteAsync(Token);

        var gap = Assert.Single(writer.Gaps);
        Assert.Equal(("recordingOverflow", 18L), (gap.Reason, gap.LostCount));
        Assert.Equal(new ReceiptInterval(At(1), At(18).AddTicks(1)), gap.Interval);
        Assert.DoesNotContain(writer.Rows, r => r.Report.ReceivedTimestamp >= gap.Interval.From && r.Report.ReceivedTimestamp < gap.Interval.To);
    }

    [Fact]
    public async Task Upstream_losses_merge_only_when_no_report_survived_between_them()
    {
        var writer = new Writer();
        await using var recorder = new HistoryRecorder(writer, fixture.Time, new(BatchSize: 1));
        var channel = IngestionChannel.Uncontrollable(new() { ChannelCapacity = 1 }, recorder);
        void Arrive(int second) => Assert.True(channel.Writer.TryWrite(
            new(TestFixture.Make("unit-a", second, At(second)), At(second))));
        Record(recorder, 0);
        await writer.Entered.Task.WaitAsync(Token);
        Arrive(1);
        Arrive(2); // 1 is lost.
        Assert.True(channel.Reader.TryRead(out var survivor));
        Record(recorder, 2);
        Assert.Equal(At(2), survivor.ReceivedAt);
        Arrive(3);
        Arrive(4); // 3 is lost, after the survivor.
        Arrive(5); // 4 is lost, directly after 3.
        writer.Release.SetResult();
        await recorder.CompleteAsync(Token);

        Assert.Equal(
            [(new ReceiptInterval(At(1), At(1).AddTicks(1)), 1L), (new ReceiptInterval(At(3), At(4).AddTicks(1)), 2L)],
            writer.Gaps.Select(g => (g.Interval, g.LostCount!.Value)));
    }

    [Fact]
    public async Task Evidence_is_committed_with_the_next_batch_in_one_write()
    {
        using var store = await Store();
        var writer = new Durable(store);
        await using var recorder = new HistoryRecorder(writer, fixture.Time, new(Capacity: 2, BatchSize: 1));
        Record(recorder, 0);
        await writer.Entered.Task.WaitAsync(Token);
        for (var second = 1; second <= 5; second++)
        {
            Record(recorder, second);
        }
        writer.Release.SetResult();
        await recorder.CompleteAsync(Token);

        Assert.Equal(0, writer.SeparateLossWrites);
        Assert.Equal([(1, 0), (1, 1), (1, 0)], writer.Writes);
        Assert.Equal(3, Assert.Single((await store.GetCoverageAsync(Between(0, 10), Token)).Gaps).LostCount);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task One_failed_batch_leaves_later_history_complete(bool combined)
    {
        using var store = await Store();
        var durable = new Durable(store) { BatchFailures = 1 };
        durable.Release.SetResult();
        IHistoryWriter writer = combined ? durable : new Separate(durable);
        await using var recorder = new HistoryRecorder(writer, fixture.Time, new(BatchSize: 1) { MaxAttempts = 1 });
        await recorder.CheckpointAsync("gw", RecorderEvent.Started, Token);
        Record(recorder, 1);
        await Until(() => recorder.Status is { Lost: 1, Uncertain: false });
        Record(recorder, 2);
        await Until(() => recorder.Status.Committed == 1);
        fixture.Time.SetUtcNow(At(5));
        await recorder.CheckpointAsync("gw", RecorderEvent.Checkpoint, Token);

        Assert.False(recorder.IsUncertain(Between(2, 5)));
        Assert.Equal(CoverageStatus.Complete, (await store.GetCoverageAsync(Between(2, 5), Token)).Status);
        // The failed interval stays unknown, from storage.
        var failed = await store.GetCoverageAsync(Between(1, 2), Token);
        Assert.Equal(CoverageStatus.Unknown, failed.Status);
        Assert.Equal(("writeFailure", true, 1L), Assert.Single(failed.Gaps) is var g ? (g.Reason, g.Uncertain, g.LostCount) : default);
        await recorder.CompleteAsync(Token);
        fixture.Time.SetUtcNow(At(6));
        await recorder.CheckpointAsync("gw", RecorderEvent.Stopped, Token);
        Assert.Equal(CoverageStatus.Complete, (await store.GetCoverageAsync(Between(2, 6), Token)).Status);
    }

    [Fact]
    public async Task Evidence_that_cannot_be_stored_yet_stays_uncertain_and_is_retried()
    {
        using var store = await Store();
        var writer = new Durable(store) { BatchFailures = 1, LossFailures = 1 };
        writer.Release.SetResult();
        var options = new RecordingOptions(BatchSize: 1) { MaxAttempts = 1 };
        await using var recorder = new HistoryRecorder(writer, fixture.Time, options);
        await recorder.CheckpointAsync("gw", RecorderEvent.Started, Token);
        Record(recorder, 1);
        await Until(() => recorder.Status.Failures == 2);
        fixture.Time.SetUtcNow(At(1).AddMilliseconds(500));
        await recorder.CheckpointAsync("gw", RecorderEvent.Checkpoint, Token);

        Assert.True(recorder.Status.Uncertain);
        Assert.True(recorder.IsUncertain(Between(0, 5)));
        Assert.False(recorder.IsUncertain(Between(2, 5)));
        Assert.Equal([new ReceiptInterval(At(0), At(1))], (await store.GetCoverageAsync(Between(0, 5), Token)).Covered);

        // Advance until the paced retry has stored it.
        await Until(() =>
        {
            fixture.Time.Advance(options.MaxRetryDelay);
            return !recorder.Status.Uncertain;
        });
        Assert.False(recorder.IsUncertain(Between(0, 5)));
        Assert.Equal("writeFailure", Assert.Single((await store.GetCoverageAsync(Between(0, 5), Token)).Gaps).Reason);
    }

    [Fact]
    public async Task Losses_beyond_the_evidence_bound_become_one_uncertain_gap_and_then_settle()
    {
        var writer = new Writer();
        await using var recorder = new HistoryRecorder(writer, fixture.Time, new(Capacity: 1, BatchSize: 1));
        var channel = IngestionChannel.Uncontrollable(new() { ChannelCapacity = 1 }, recorder);
        Record(recorder, 0);
        await writer.Entered.Task.WaitAsync(Token);
        // Every upstream loss is separated by a survivor, so none can merge.
        for (var i = 0; i < 70; i++)
        {
            var second = 1 + i * 3;
            var report = TestFixture.Make("unit-a", second, At(second));
            Assert.True(channel.Writer.TryWrite(new(report, At(second))));
            Assert.True(channel.Writer.TryWrite(new(report, At(second + 1))));
            Assert.True(channel.Reader.TryRead(out _));
            Record(recorder, second + 2);
        }
        Assert.True(recorder.Status.Uncertain);
        writer.Release.SetResult();
        await recorder.CompleteAsync(Token);

        Assert.False(recorder.Status.Uncertain);
        var unproven = Assert.Single(writer.Gaps, g => g.Uncertain);
        Assert.Equal(("unproven", (long?)null), (unproven.Reason, unproven.LostCount));
    }

    [Fact]
    public async Task A_rejected_combined_write_stores_neither_rows_nor_gaps()
    {
        using var store = await Store();
        var writer = new Writer();
        writer.Release.SetResult();
        await using (var recorder = new HistoryRecorder(writer, fixture.Time, new(BatchSize: 1)))
        {
            Record(recorder, 1);
            Record(recorder, 2);
            await recorder.CompleteAsync(Token);
        }
        var gap = new RecordingGap(Between(3, 4), "recordingOverflow", false, 2);
        await store.WriteBatchAsync([writer.Rows[0]], [], Token);

        // Reusing an observation reference rejects the batch.
        await Assert.ThrowsAsync<ArgumentException>(() => store.WriteBatchAsync([writer.Rows[1], writer.Rows[0]], [gap], Token));
        Assert.Empty((await store.GetCoverageAsync(Between(0, 10), Token)).Gaps);

        // A retry of a committed write adds nothing again.
        await store.WriteBatchAsync([writer.Rows[1]], [gap], Token);
        await store.WriteBatchAsync([writer.Rows[1]], [gap], Token);
        Assert.Single((await store.GetCoverageAsync(Between(0, 10), Token)).Gaps);
        await store.WriteBatchAsync([], [gap with { Interval = Between(5, 6) }], Token);
        Assert.Equal(2, (await store.GetCoverageAsync(Between(0, 10), Token)).Gaps.Length);
    }

    private async Task<SqliteHistoryStore> Store()
    {
        var store = new SqliteHistoryStore(path);
        await store.SaveCatalogAsync(fixture.Catalog.Manifest, Token);
        return store;
    }

    private sealed class Writer : IHistoryWriter, IHistoryCoverage
    {
        public readonly TaskCompletionSource Entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public readonly TaskCompletionSource Release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public readonly List<RecordingGap> Gaps = [];
        public readonly List<AcceptedOccurrence> Rows = [];

        public async Task<StoragePosition> WriteBatchAsync(ImmutableArray<AcceptedOccurrence> batch, CancellationToken cancellationToken)
        {
            Entered.TrySetResult();
            await Release.Task.WaitAsync(cancellationToken);
            Rows.AddRange(batch);
            return new("test", Rows.Count.ToString(CultureInfo.InvariantCulture));
        }

        public Task RecordLossAsync(RecordingGap gap, CancellationToken cancellationToken)
        {
            Gaps.Add(gap);
            return Task.CompletedTask;
        }

        public Task RecordLifecycleAsync(RecorderMarker marker, CancellationToken cancellationToken) => Task.CompletedTask;
        public Task<HistoryCoverage> GetCoverageAsync(ReceiptInterval interval, CancellationToken cancellationToken) =>
            throw new NotSupportedException();
    }

    /// <summary>The real store behind injected failures. Evidence shares the batch's transaction.</summary>
    private sealed class Durable(SqliteHistoryStore store) : IHistoryEvidenceWriter, IHistoryCoverage
    {
        public readonly TaskCompletionSource Entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public readonly TaskCompletionSource Release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public readonly List<(int Rows, int Gaps)> Writes = [];
        public int BatchFailures;
        public int LossFailures;
        public int SeparateLossWrites;

        public Task<StoragePosition> WriteBatchAsync(ImmutableArray<AcceptedOccurrence> batch, CancellationToken cancellationToken) =>
            WriteBatchAsync(batch, [], cancellationToken);

        public async Task<StoragePosition> WriteBatchAsync(ImmutableArray<AcceptedOccurrence> batch,
            ImmutableArray<RecordingGap> gaps, CancellationToken cancellationToken)
        {
            Entered.TrySetResult();
            await Release.Task.WaitAsync(cancellationToken);
            if (!batch.IsEmpty ? BatchFailures-- > 0 : LossFailures-- > 0)
            {
                throw new IOException("synthetic unavailable store");
            }
            Writes.Add((batch.Length, gaps.Length));
            return await store.WriteBatchAsync(batch, gaps, cancellationToken);
        }

        public Task RecordLossAsync(RecordingGap gap, CancellationToken cancellationToken)
        {
            SeparateLossWrites++;
            return store.RecordLossAsync(gap, cancellationToken);
        }

        public Task RecordLifecycleAsync(RecorderMarker marker, CancellationToken cancellationToken) =>
            store.RecordLifecycleAsync(marker, cancellationToken);
        public Task<HistoryCoverage> GetCoverageAsync(ReceiptInterval interval, CancellationToken cancellationToken) =>
            store.GetCoverageAsync(interval, cancellationToken);
    }

    /// <summary>A writer without combined writes: batches and gaps are stored separately.</summary>
    private sealed class Separate(Durable inner) : IHistoryWriter, IHistoryCoverage
    {
        public Task<StoragePosition> WriteBatchAsync(ImmutableArray<AcceptedOccurrence> batch, CancellationToken cancellationToken) =>
            inner.WriteBatchAsync(batch, cancellationToken);
        public Task RecordLossAsync(RecordingGap gap, CancellationToken cancellationToken) => inner.RecordLossAsync(gap, cancellationToken);
        public Task RecordLifecycleAsync(RecorderMarker marker, CancellationToken cancellationToken) =>
            inner.RecordLifecycleAsync(marker, cancellationToken);
        public Task<HistoryCoverage> GetCoverageAsync(ReceiptInterval interval, CancellationToken cancellationToken) =>
            inner.GetCoverageAsync(interval, cancellationToken);
    }
}
