using System.Collections.Immutable;
using System.Text.Json;
using Moav.Application;
using Moav.Application.History.Contracts;
using Moav.Application.History.Models;
using Moav.Application.History.Recording;
using Moav.Application.Ingestion;
using Moav.Application.Live;
using Moav.Infrastructure.Sqlite;
using Moav.Provider.Abstractions;

internal static partial class Program
{
    private sealed class BlockedWriter(SqliteHistoryStore store) : IHistoryWriter, IHistoryCoverage
    {
        public TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public async Task<StoragePosition> WriteBatchAsync(ImmutableArray<AcceptedOccurrence> batch, CancellationToken cancellationToken)
        {
            Entered.TrySetResult();
            await Release.Task.WaitAsync(cancellationToken);
            return await store.WriteBatchAsync(batch, cancellationToken);
        }

        public Task<HistoryCoverage> GetCoverageAsync(ReceiptInterval interval, CancellationToken cancellationToken) => store.GetCoverageAsync(interval, cancellationToken);
        public Task RecordLifecycleAsync(RecorderMarker marker, CancellationToken cancellationToken) => store.RecordLifecycleAsync(marker, cancellationToken);
        public Task RecordLossAsync(RecordingGap gap, CancellationToken cancellationToken) => store.RecordLossAsync(gap, cancellationToken);
    }

    private static async Task CheckSaturation(SqliteHistoryStore store, CancellationToken token)
    {
        var writer = new BlockedWriter(store);
        var options = new IngestionOptions { ChannelCapacity = 1 };
        var time = TimeProvider.System;
        await using var recorder = new HistoryRecorder(writer, time, new(1, 1));
        var channel = IngestionChannel.Uncontrollable(options, recorder);
        var processor = new IngestionProcessor(Catalog, new LiveState(Catalog, time, options), time, options, new(16), "overflow", recorder: recorder);
        var report = new IncomingReport("lab.a", null, "lab.a.x0", 1, JsonElement.Parse("""{"f0":1}"""));
        var stamp = DateTimeOffset.UnixEpoch;
        var boundary = await store.GetPositionAsync(token);
        try
        {
            processor.Process(new AdmittedReport(report, stamp));
            await writer.Entered.Task.WaitAsync(token);
            for (int i = 0; i < 2; i++) { Require(channel.Writer.TryWrite(new(report, stamp)) && channel.Depth == 1, "ingress bound"); }
            channel.Writer.Complete();
            await processor.RunAsync(channel.Reader, token);
            processor.Process(new AdmittedReport(report, stamp));
            Require(recorder.Status.Depth == 1 && recorder.Status.InFlight == 1, "recorder bound");
        }
        finally { writer.Release.TrySetResult(); }
        await recorder.CompleteAsync(token);
        var status = recorder.Status;
        Require(channel.Lost == 1 && status is { Accepted: 3, IngestionLost: 1, Lost: 1, Committed: 2, Overflows: 1, Uncertain: false }, "loss accounting");
        var gaps = (await store.GetCoverageAsync(new(stamp, stamp.AddSeconds(1)), token)).Gaps;
        Require(gaps.Length == 2 && gaps.All(g => g.LostCount == 1) && gaps.Select(g => g.Reason).Order(StringComparer.Ordinal).SequenceEqual(["ingestionOverflow", "recordingOverflow"]), "gap disclosure");
        var retained = await store.RecoverAsync(new(boundary, status.Position!), token);
        Require(retained.Items.Select(i => i.Occurrence.Report.IngestionSequence).SequenceEqual([1L, 3L]), "overflow survivors");
        Console.Error.WriteLine("Saturation passed. Offered 4, ingress lost 1, accepted 3, recorder lost 1, committed 2. Both gaps persisted.");
    }
}
