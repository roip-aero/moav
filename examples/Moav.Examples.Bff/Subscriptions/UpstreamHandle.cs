using Moav.Client;
using Moav.Contracts.Subscriptions;

namespace Moav.Examples.Bff.Subscriptions;

/// <summary>Connection the upstream data belongs to; a restored subscription gets a new one.</summary>
internal readonly record struct Epoch(string GatewaySessionId, long Generation);

/// <summary>The common view of the public signal and report handles.</summary>
internal abstract class UpstreamHandle<TSnapshot, TBatch>
    where TSnapshot : class
    where TBatch : class
{
    public abstract string SubscriptionId { get; }

    public abstract SubscriptionStatus Status { get; }

    public abstract TSnapshot? Snapshot { get; }

    public abstract RecoveryOutcome? LastRecovery { get; }

    /// <summary>
    /// Batches lost with no other signal. Only DropOldest loses them that way: under Fault the handle fails, or a backfill
    /// reports the loss in its outcome.
    /// </summary>
    public abstract long SilentDrops { get; }

    /// <summary>Epoch of the accepted acknowledgement; null while a restore has not been acknowledged yet.</summary>
    public Epoch? Acknowledged
    {
        get
        {
            try
            {
                return AckEpoch;
            }
            catch (InvalidOperationException)
            {
                return null;
            }
        }
    }

    protected abstract Epoch AckEpoch { get; }

    public abstract Epoch EpochOf(TBatch batch);

    public abstract Epoch EpochOf(TSnapshot snapshot);

    public abstract IAsyncEnumerable<TBatch> ReadAllAsync(CancellationToken cancellationToken);

    public abstract void Watch(EventHandler handler);

    public abstract ValueTask DisposeAsync();
}

internal sealed class SignalHandle(ISignalSubscription handle) : UpstreamHandle<SignalSnapshot, SignalBatch>
{
    public override string SubscriptionId => handle.SubscriptionId;

    public override SubscriptionStatus Status => handle.Status;

    public override SignalSnapshot? Snapshot => handle.Snapshot;

    public override RecoveryOutcome? LastRecovery => handle.LastRecovery;

    public override long SilentDrops => handle.OverflowPolicy == SubscriptionOverflowPolicy.DropOldest ? handle.DroppedBatches : 0;

    protected override Epoch AckEpoch => new(handle.Ack.GatewaySessionId, handle.Ack.Generation);

    public override Epoch EpochOf(SignalBatch batch) => new(batch.GatewaySessionId, batch.Generation);

    public override Epoch EpochOf(SignalSnapshot snapshot) => new(snapshot.GatewaySessionId, snapshot.Generation);

    public override IAsyncEnumerable<SignalBatch> ReadAllAsync(CancellationToken cancellationToken) =>
        handle.ReadAllAsync(cancellationToken);

    public override void Watch(EventHandler handler) => handle.StatusChanged += handler;

    public override ValueTask DisposeAsync() => handle.DisposeAsync();
}

internal sealed class ReportHandle(IReportSubscription handle) : UpstreamHandle<ReportSnapshot, ReportBatch>
{
    public override string SubscriptionId => handle.SubscriptionId;

    public override SubscriptionStatus Status => handle.Status;

    public override ReportSnapshot? Snapshot => handle.Snapshot;

    public override RecoveryOutcome? LastRecovery => handle.LastRecovery;

    public override long SilentDrops => handle.OverflowPolicy == SubscriptionOverflowPolicy.DropOldest ? handle.DroppedBatches : 0;

    protected override Epoch AckEpoch => new(handle.Ack.GatewaySessionId, handle.Ack.Generation);

    public override Epoch EpochOf(ReportBatch batch) => new(batch.GatewaySessionId, batch.Generation);

    public override Epoch EpochOf(ReportSnapshot snapshot) => new(snapshot.GatewaySessionId, snapshot.Generation);

    public override IAsyncEnumerable<ReportBatch> ReadAllAsync(CancellationToken cancellationToken) =>
        handle.ReadAllAsync(cancellationToken);

    public override void Watch(EventHandler handler) => handle.StatusChanged += handler;

    public override ValueTask DisposeAsync() => handle.DisposeAsync();
}
