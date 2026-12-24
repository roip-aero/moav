using System.Runtime.CompilerServices;
using Moav.Contracts.History;
using Moav.Contracts.Identity;
using Moav.Contracts.Observations;
using Moav.Contracts.Subscriptions;

namespace Moav.Client.Internal;

internal sealed partial class SignalSubscription
{
    private HashSet<StreamKey> expected;
    private readonly List<CurrentReportState> reportStates = [];
    private SubscribeSignalsRequest? replacement;
    internal bool Reports { get; init; }
    internal RecoveryOptions Recovery { get; init; } = new();
    internal SemaphoreSlim Changes { get; } = new(1, 1);
    internal CancellationTokenSource Ended { get; } = new();
    private ReportSnapshot? ReportSnapshot { get; set; }
    ReportSnapshot? IReportSubscription.Snapshot => ReportSnapshot;
    IReadOnlyList<ReportKey> IReportSubscription.Streams => Streams.Select(k => new ReportKey(k.ProviderId, k.EntityId, k.Id)).ToArray();
    ReportSubscriptionAck IReportSubscription.Ack
    {
        get
        {
            var current = Ack;
            return new(current.GatewaySessionId, current.Generation, SubscriptionId, current.Revision, true, current.Effective, []);
        }
    }

    async IAsyncEnumerable<ReportBatch> IReportSubscription.ReadAllAsync([EnumeratorCancellation] CancellationToken cancellationToken)
    {
        await foreach (var batch in buffer.Reader.ReadAllAsync(cancellationToken).ConfigureAwait(false))
        {
            cancellationToken.ThrowIfCancellationRequested();
            yield return (ReportBatch)batch;
        }
    }

    public Task UpdateAsync(UpdateSignalSubscriptionRequest request, CancellationToken cancellationToken) =>
        owner.ReplaceAsync(this, new(request.SubscriptionId, request.Streams, request.Delivery, request.IntervalMs, request.QualityPolicy, request.IncludeSnapshot), cancellationToken);

    public Task UpdateAsync(UpdateReportSubscriptionRequest request, CancellationToken cancellationToken) =>
        owner.ReplaceAsync(this, new(request.SubscriptionId, request.Streams.Select(k => new StreamKey(k.ProviderId, k.EntityId, k.ReportId)).ToArray(), request.Delivery, request.IntervalMs, request.QualityPolicy, request.IncludeSnapshot), cancellationToken);

    internal void SetReplacement(SubscribeSignalsRequest? next)
    {
        lock (sync)
        {
            if (next != null && (next.SubscriptionId != SubscriptionId || Status != SubscriptionStatus.Live))
            {
                throw new InvalidOperationException("Replacement requires the same live subscription.");
            }
            if (next == null && replacement != null && LastDeliveryGap is { Closed: true } gap &&
                gap.Generation == ack?.Generation && gap.SubscriptionRevision == ack.Revision)
            {
                owner.OnGatewayClosedSubscription(this, gap);
            }
            replacement = next;
        }
    }

    internal bool Resume(long epoch, string transport)
    {
        lock (sync)
        {
            if (Status != SubscriptionStatus.Interrupted || Epoch >= epoch)
            {
                return false;
            }

            BeginInvocation();
            Epoch = epoch;
            TransportId = transport;
            WireId = Guid.NewGuid().ToString("N");
            Failure = null;
            BeginRecovery();
            ResetRevision(Request with { IncludeSnapshot = Recovery.Mode != RecoveryMode.LiveOnly }, updating: false);
            SetStatus(SubscriptionStatus.Recovering);
            MarkPossiblyRegistered();
            return true;
        }
    }

    private void ResetRevision(SubscribeSignalsRequest next, bool updating)
    {
        expected = [.. next.Streams];
        if (updating)
        {
            expected.ExceptWith(selected);
        }
        selected.Clear();
        selected.UnionWith(next.Streams);
        Request = next;
        snapshotStates.Clear();
        reportStates.Clear();
        snapshotStreams.Clear();
        boundary = null;
        snapshot = null;
        ReportSnapshot = null;
        lastBatchSequence = 0;
        ack = eventAck = null;
        acknowledged = new(TaskCreationOptions.RunContinuationsAsynchronously);
        snapshotReady = new(TaskCreationOptions.RunContinuationsAsynchronously);
        _ = snapshotReady.Task.ContinueWith(static t => _ = t.Exception, CancellationToken.None, TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
        // Reconnecting the same historical selection retains both queued observations and their identities.
        while ((updating || Recovery.Mode != RecoveryMode.HistoricalBackfill) && buffer.Reader.TryRead(out _))
        {
            Interlocked.Increment(ref discarded);
        }
    }

    internal void OnReports(object message)
    {
        lock (sync)
        {
            if (Hold(message))
            {
                return;
            }

            if (message is ReportBatch batch)
            {
                ApplyReports(batch);
            }
            else
            {
                ApplyReports((ReportSnapshotChunk)message);
            }
        }
        ReportViolation();
    }

    private void ApplyReports(ReportSnapshotChunk chunk)
    {
        if (!Matches(chunk.GatewaySessionId, chunk.Generation, chunk.SubscriptionId, chunk.SubscriptionRevision))
        {
            return;
        }

        if (!Request.IncludeSnapshot || snapshot != null || (boundary != null && boundary != chunk.BoundarySequence))
        {
            Interlocked.Increment(ref discarded);
            return;
        }
        boundary = chunk.BoundarySequence;
        foreach (var state in chunk.States)
        {
            if (state is null)
            {
                violation = "Null report snapshot state";
                return;
            }
            var key = new StreamKey(state.ProviderId, state.EntityId, state.ReportId);
            if (!expected.Contains(key) || !snapshotStreams.Add(key) || state.Latest is { } o &&
                (new StreamKey(o.ProviderId, o.EntityId, o.ReportId) != key || o.GatewaySessionId != chunk.GatewaySessionId || o.IngestionSequence > boundary))
            {
                violation = "Invalid report snapshot state";
                return;
            }
            reportStates.Add(state);
        }
    }

    private void ApplyReports(ReportBatch batch)
    {
        if (!Matches(batch.GatewaySessionId, batch.Generation, batch.SubscriptionId, batch.SubscriptionRevision))
        {
            return;
        }

        if (snapshot == null && Request.IncludeSnapshot || batch.BatchSequence <= lastBatchSequence)
        {
            Interlocked.Increment(ref discarded);
            return;
        }
        if (batch.Observations.Any(o => o is null || o.GatewaySessionId != batch.GatewaySessionId || o.IngestionSequence <= boundary || !selected.Contains(new(o.ProviderId, o.EntityId, o.ReportId))))
        {
            violation = "Invalid report batch";
            return;
        }
        AdvanceSequence(batch.BatchSequence);
        if (!Receive(batch))
        {
            owner.OnSubscriptionOverflow(this);
        }
    }
}
