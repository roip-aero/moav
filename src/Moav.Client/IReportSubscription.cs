using Moav.Contracts.History;
using Moav.Contracts.Observations;
using Moav.Contracts.Subscriptions;

namespace Moav.Client;

public partial interface ICommunicationClient
{
    Task<IReportSubscription> SubscribeReportsAsync(SubscribeReportsRequest request, RecoveryOptions recovery, CancellationToken cancellationToken = default);

    Task<IReportSubscription> SubscribeReportsAsync(SubscribeReportsRequest request, CancellationToken cancellationToken = default);
}

public sealed record ReportSnapshot(
    string GatewaySessionId,
    long Generation,
    int SubscriptionRevision,
    long BoundarySequence,
    IReadOnlyList<CurrentReportState> States);

public interface IReportSubscription : IAsyncDisposable
{
    string SubscriptionId { get; }

    Task UpdateAsync(UpdateReportSubscriptionRequest request, CancellationToken cancellationToken = default);

    IReadOnlyList<ReportKey> Streams { get; }

    ReportSubscriptionAck Ack { get; }

    EffectiveDelivery? Effective { get; }

    ReportSnapshot? Snapshot { get; }

    SubscriptionStatus Status { get; }

    Exception? Failure { get; }

    Task Completion { get; }

    event EventHandler? StatusChanged;

    long DiscardedEvents { get; }

    int BufferCapacity { get; }

    SubscriptionOverflowPolicy OverflowPolicy { get; }

    long DroppedBatches { get; }

    long Discontinuities { get; }

    long LostObservations { get; }

    DeliveryGap? LastDeliveryGap { get; }

    IAsyncEnumerable<ReportBatch> ReadAllAsync(CancellationToken cancellationToken = default);

    /// <summary>Last historical restoration. Batch sequence zero denotes recovered occurrences in commit order.
    /// Their observations retain the original gateway session and ingestion sequence.</summary>
    RecoveryOutcome? LastRecovery { get; }
}
