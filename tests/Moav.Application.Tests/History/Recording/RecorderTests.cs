using System.Collections.Immutable;
using Moav.Application.History.Contracts;
using Moav.Application.History.Models;
using Moav.Application.History.Recording;
using Moav.Application.Ingestion;
using Moav.Contracts.Identity;
using Moav.Contracts.Subscriptions;

namespace Moav.Application.Tests.History.Recording;

public class RecorderTests
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;
    private readonly TestFixture fixture = new();
    private readonly Writer writer = new();

    private IngestionProcessor Processor(HistoryRecorder recorder) =>
        new(fixture.Catalog, fixture.Live, fixture.Time, fixture.Options, fixture.Diagnostics, "gw", recorder: recorder);

    [Fact]
    public async Task Blocked_count_flush_does_not_delay_publication_or_reorder_final_occurrences()
    {
        await using var recorder = new HistoryRecorder(writer, fixture.Time, new(BatchSize: 2));
        var processor = Processor(recorder);
        var key = new StreamKey(TestFixture.ProviderId, "unit-a", "a.level");
        var subscription = fixture.Live.Subscribe("c", new("s", [key], DeliveryMode.EveryObservation)).Subscription!;
        processor.Process(TestFixture.Make("unit-a", 1, TestFixture.Start));
        var late = processor.Process(TestFixture.Make("unit-a", 2, TestFixture.Start.AddSeconds(-1)));
        await writer.Entered.Task.WaitAsync(Token);
        processor.Process(TestFixture.Make("unit-a", 3, TestFixture.Start.AddSeconds(1)));
        processor.Process(TestFixture.Report(TestFixture.ReportNames("invalid-").First()));
        Assert.Single(fixture.Diagnostics.Recent());
        Assert.Equal(3, fixture.Live.Query([key]).Single().Latest!.IngestionSequence);
        Assert.Equal(3, subscription.Drain(10).Observations.Count);
        Assert.Empty(writer.Rows);
        writer.Release.SetResult();
        await recorder.CompleteAsync(Token);
        Assert.Equal([1L, 2, 3], writer.Rows.Select(x => x.Report.IngestionSequence));
        Assert.Same(late.Report, writer.Rows[1].Report);
        Assert.Equal(late.Signals, writer.Rows[1].Signals.AsEnumerable());
        Assert.Equal(new StoragePosition("test", "3"), recorder.Status.Position);
    }

    [Fact]
    public async Task Saturation_evicts_oldest_and_separates_upstream_loss_from_accepted_totals()
    {
        await using var recorder = new HistoryRecorder(writer, fixture.Time, new(Capacity: 1, BatchSize: 1));
        var channel = IngestionChannel.Uncontrollable(new() { ChannelCapacity = 1 }, recorder);
        var processor = Processor(recorder);
        processor.Process(TestFixture.Make("unit-a", 1, TestFixture.Start));
        await writer.Entered.Task.WaitAsync(Token);
        try
        {
            for (int i = 2; i <= 3; i++)
            {
                Assert.True(channel.Writer.TryWrite(new(TestFixture.Make("unit-a", i, TestFixture.Start), TestFixture.Start)));
            }
            channel.Writer.Complete();
            await processor.RunAsync(channel.Reader, Token);
            fixture.Time.Advance(TimeSpan.FromSeconds(1));
            processor.Process(TestFixture.Make("unit-a", 4, TestFixture.Start));
            Assert.Equal(1, channel.Lost);
            Assert.Equal(TimeSpan.FromSeconds(1), recorder.Status.Lag);
            Assert.Equal(1, recorder.Status.Depth);
        }
        finally
        {
            writer.Release.SetResult();
        }
        await recorder.CompleteAsync(Token);
        var status = recorder.Status;
        Assert.Equal((3L, 3L, 2L, 1L, 1L, 1L), (status.Accepted, status.Queued, status.Committed, status.Lost, status.IngestionLost, status.Overflows));
        Assert.False(status.Uncertain);
        Assert.Equal([1L, 3L], writer.Rows.Select(x => x.Report.IngestionSequence));
        Assert.Equal(["ingestionOverflow", "recordingOverflow"], writer.Gaps.Select(g => g.Reason));
        Assert.All(writer.Gaps, g =>
        {
            Assert.Equal(1, g.LostCount);
            Assert.Equal(new ReceiptInterval(TestFixture.Start, TestFixture.Start.AddTicks(1)), g.Interval);
        });
    }

    [Theory]
    [InlineData(1)]
    [InlineData(3)]
    public async Task Retry_preserves_fifo_and_exhaustion_allows_next_write(int failures)
    {
        writer.FailuresRemaining = failures;
        writer.Release.SetResult();
        await using var recorder = new HistoryRecorder(writer, fixture.Time, new(BatchSize: 1)
        {
            MaxAttempts = 3,
            RetryDelay = TimeSpan.FromSeconds(1),
            MaxRetryDelay = TimeSpan.FromSeconds(1),
        });
        var processor = Processor(recorder);
        processor.Process(TestFixture.Make("unit-a", 1, TestFixture.Start));
        await writer.Entered.Task.WaitAsync(Token);
        processor.Process(TestFixture.Make("unit-a", 2, TestFixture.Start.AddSeconds(1)));
        Assert.Equal(2, fixture.Live.Query([new(TestFixture.ProviderId, "unit-a", "a.level")]).Single().Latest!.IngestionSequence);
        for (int i = 1; i <= Math.Min(2, failures); i++)
        {
            while (recorder.Status.Retries < i)
            {
                Token.ThrowIfCancellationRequested();
                await Task.Yield();
            }
            fixture.Time.Advance(TimeSpan.FromSeconds(1));
        }
        await recorder.CompleteAsync(Token);
        Assert.Equal(failures, recorder.Status.Failures);
        Assert.Equal(Math.Min(2, failures), recorder.Status.Retries);
        Assert.Equal(failures == 1 ? new long[] { 1, 2 } : [2], writer.Rows.Select(x => x.Report.IngestionSequence));
        Assert.Equal(failures == 1 ? 0 : 1, recorder.Status.Lost);
        Assert.Equal(failures == 1 ? 0 : 1, writer.Gaps.Count);
    }

    [Fact]
    public void Disabled_recording_keeps_live_and_rejection_behavior()
    {
        Assert.True(fixture.Processor.Process(TestFixture.Make("unit-a", 1, TestFixture.Start)).Accepted);
        var invalid = TestFixture.Report("invalid-unknown-enum");
        Assert.False(fixture.Processor.Process(invalid).Accepted);
        var diagnostic = Assert.Single(fixture.Diagnostics.Recent());
        Assert.DoesNotContain(invalid.Data.GetRawText(), diagnostic.Detail);
        Assert.True(diagnostic.Detail.Length <= IngestionDiagnostics.MaxFieldLength);
    }

    [Fact]
    public async Task Timer_flushes_partial_batch_from_oldest_offer()
    {
        var interval = TimeSpan.FromSeconds(2);
        await using var recorder = new HistoryRecorder(writer, fixture.Time, new() { FlushInterval = interval });
        var processor = Processor(recorder);
        processor.Process(TestFixture.Make("unit-a", 1, TestFixture.Start));
        fixture.Time.Advance(TimeSpan.FromSeconds(1));
        processor.Process(TestFixture.Make("unit-a", 2, TestFixture.Start));
        Assert.False(writer.Entered.Task.IsCompleted);
        fixture.Time.Advance(TimeSpan.FromSeconds(1));
        await writer.Entered.Task.WaitAsync(Token);
        writer.Release.SetResult();
        await recorder.CompleteAsync(Token);
        Assert.Equal(2, recorder.Status.Committed);
        Assert.Equal(TimeSpan.Zero, recorder.Status.Lag);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Interrupted_shutdown_accounts_for_queued_and_inflight_once(bool cancel)
    {
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(Token);
        var options = new RecordingOptions(BatchSize: 1);
        await using var recorder = new HistoryRecorder(writer, fixture.Time, options);
        var processor = Processor(recorder);
        processor.Process(TestFixture.Make("unit-a", 1, TestFixture.Start));
        await writer.Entered.Task.WaitAsync(Token);
        processor.Process(TestFixture.Make("unit-a", 2, TestFixture.Start));
        var completion = recorder.CompleteAsync(cancellation.Token);
        if (cancel)
        {
            await cancellation.CancelAsync();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => completion);
        }
        else
        {
            fixture.Time.Advance(options.ShutdownTimeout);
            await completion;
        }
        await recorder.CompleteAsync(Token);
        Assert.Equal(2, recorder.Status.Unresolved);
        Assert.True(recorder.Status.Uncertain);
        Assert.Equal(0, recorder.Status.Committed);
        Assert.Equal(0, recorder.Status.Depth);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Shutdown_observes_late_writer_and_reconciles_commit(bool fault)
    {
        writer.IgnoreCancellation = true;
        writer.FailuresRemaining = fault ? 1 : 0;
        var options = new RecordingOptions(BatchSize: 1);
        var recorder = new HistoryRecorder(writer, fixture.Time, options);
        var report = Processor(recorder).Process(TestFixture.Make("unit-a", 1, TestFixture.Start)).Report!;
        await writer.Entered.Task.WaitAsync(Token);
        var shutdown = recorder.DisposeAsync();
        fixture.Time.Advance(options.ShutdownTimeout);
        await shutdown;
        Assert.Equal(1, recorder.Status.Unresolved);
        Assert.False(recorder.Completion.IsCompleted);
        writer.Release.SetResult();
        await recorder.Completion.WaitAsync(Token);
        Assert.False(recorder.IsPending(report.ObservationRef));
        Assert.Equal(fault ? 1 : 0, recorder.Status.Failures);
        Assert.Equal(fault ? 1 : 0, recorder.Status.Unresolved);
        Assert.Equal(fault ? 0 : 1, recorder.Status.Committed);
    }

    [Fact]
    public async Task Missing_receipt_interval_marks_uncertainty_without_inventing_a_gap()
    {
        await using var recorder = new HistoryRecorder(writer, fixture.Time, new());
        var channel = IngestionChannel.Uncontrollable(new() { ChannelCapacity = 1 }, recorder);
        var report = TestFixture.Make("unit-a", 1, TestFixture.Start);
        Assert.True(channel.Writer.TryWrite(new(report, DateTimeOffset.MaxValue)));
        Assert.True(channel.Writer.TryWrite(new(report, TestFixture.Start)));
        await recorder.CompleteAsync(Token);
        Assert.True(recorder.Status.Uncertain);
        Assert.Equal(1, recorder.Status.IngestionLost);
        Assert.Equal(0, recorder.Status.Accepted);
        Assert.Empty(writer.Gaps);
    }

    [Fact]
    public async Task Graceful_drain_preserves_duplicate_and_confirmed_generation()
    {
        writer.Release.SetResult();
        await using var recorder = new HistoryRecorder(writer, fixture.Time, new());
        var processor = Processor(recorder);
        var report = new AdmittedReport(TestFixture.Make("unit-a", 1, TestFixture.Start, "repeat"), TestFixture.Start)
        {
            SyntheticSessionGeneration = 4,
        };
        processor.Process(report);
        var repeat = processor.Process(report);
        await recorder.CompleteAsync(Token);
        Assert.Equal(2, writer.Rows.Count);
        Assert.NotEqual(writer.Rows[0].Report.ObservationRef, writer.Rows[1].Report.ObservationRef);
        Assert.Same(repeat.Report, writer.Rows[1].Report);
        Assert.Equal(repeat.Signals, writer.Rows[1].Signals.AsEnumerable());
        Assert.Equal(4, writer.Rows[1].SyntheticSessionGeneration);
    }

    [Fact]
    public async Task Checkpoint_advances_to_the_oldest_admission_still_being_processed()
    {
        await using var recorder = new HistoryRecorder(writer, fixture.Time, new());
        var first = recorder.Admit();
        fixture.Time.Advance(TimeSpan.FromSeconds(1));
        var second = recorder.Admit();
        fixture.Time.Advance(TimeSpan.FromSeconds(1));

        await recorder.CheckpointAsync("gw", RecorderEvent.Checkpoint, Token);
        recorder.AdmissionProcessed(first);
        await recorder.CheckpointAsync("gw", RecorderEvent.Checkpoint, Token);
        // No new evidence, so no further marker.
        await recorder.CheckpointAsync("gw", RecorderEvent.Checkpoint, Token);
        // A clean stop still requires every admission to be resolved.
        await recorder.CheckpointAsync("gw", RecorderEvent.Stopped, Token);

        Assert.Equal([first, second], writer.Markers.Select(m => m.ReceiptTime));
    }

    [Fact]
    public async Task Admission_evicted_before_processing_does_not_stall_checkpoints()
    {
        await using var recorder = new HistoryRecorder(writer, fixture.Time, new());
        var channel = IngestionChannel.Uncontrollable(new() { ChannelCapacity = 1 }, recorder);
        var evicted = recorder.Admit();
        fixture.Time.Advance(TimeSpan.FromSeconds(1));
        var kept = recorder.Admit();
        var report = TestFixture.Make("unit-a", 1, TestFixture.Start);
        Assert.True(channel.Writer.TryWrite(new(report, evicted)));
        Assert.True(channel.Writer.TryWrite(new(report, kept)));
        recorder.AdmissionProcessed(kept);
        fixture.Time.Advance(TimeSpan.FromSeconds(1));
        var now = fixture.Time.GetUtcNow();

        // Coverage stops at the loss until its evidence is stored.
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(Token);
        timeout.CancelAfter(TimeSpan.FromSeconds(10));
        while (writer.Markers.LastOrDefault()?.ReceiptTime != now)
        {
            timeout.Token.ThrowIfCancellationRequested();
            await recorder.CheckpointAsync("gw", RecorderEvent.Checkpoint, Token);
            await Task.Yield();
        }
        Assert.Equal(evicted, Assert.Single(writer.Gaps).Interval.From);
    }

    [Fact]
    public async Task Checkpoint_certifies_receipts_before_a_later_write_failure()
    {
        writer.FailuresRemaining = 1;
        // Until the failure's gap is stored, coverage may not pass the failed receipt.
        writer.GapFailuresRemaining = int.MaxValue;
        writer.Release.SetResult();
        await using var recorder = new HistoryRecorder(writer, fixture.Time, new(BatchSize: 1) { MaxAttempts = 1 });
        fixture.Time.Advance(TimeSpan.FromSeconds(1));
        var failed = fixture.Time.GetUtcNow();
        Processor(recorder).Process(new AdmittedReport(TestFixture.Make("unit-a", 1, TestFixture.Start), failed));
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(Token);
        timeout.CancelAfter(TimeSpan.FromSeconds(10));
        while (recorder.Status.Lost == 0)
        {
            timeout.Token.ThrowIfCancellationRequested();
            await Task.Yield();
        }
        fixture.Time.Advance(TimeSpan.FromSeconds(1));

        await recorder.CheckpointAsync("gw", RecorderEvent.Checkpoint, Token);

        Assert.Equal(failed, Assert.Single(writer.Markers).ReceiptTime);
    }

    private sealed class Writer : IHistoryWriter, IHistoryCoverage
    {
        public readonly List<RecorderMarker> Markers = [];
        public int FailuresRemaining;
        public int GapFailuresRemaining;
        public bool IgnoreCancellation;
        public readonly TaskCompletionSource Entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public readonly TaskCompletionSource Release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public readonly List<RecordingGap> Gaps = [];

        public Task RecordLossAsync(RecordingGap gap, CancellationToken cancellationToken)
        {
            if (GapFailuresRemaining-- > 0)
            {
                return Task.FromException(new IOException("synthetic unavailable store"));
            }
            Gaps.Add(gap);
            return Task.CompletedTask;
        }

        public Task<HistoryCoverage> GetCoverageAsync(ReceiptInterval interval, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task RecordLifecycleAsync(RecorderMarker marker, CancellationToken cancellationToken)
        {
            Markers.Add(marker);
            return Task.CompletedTask;
        }

        public readonly List<AcceptedOccurrence> Rows = [];

        public async Task<StoragePosition> WriteBatchAsync(ImmutableArray<AcceptedOccurrence> batch, CancellationToken cancellationToken)
        {
            Entered.TrySetResult();
            await Release.Task.WaitAsync(IgnoreCancellation ? CancellationToken.None : cancellationToken);
            if (FailuresRemaining-- > 0)
            {
                throw new IOException("synthetic unavailable store");
            }
            Rows.AddRange(batch);
            return new("test", Rows.Count.ToString(System.Globalization.CultureInfo.InvariantCulture));
        }
    }
}
