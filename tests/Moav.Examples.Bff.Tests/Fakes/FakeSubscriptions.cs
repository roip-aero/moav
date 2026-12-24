using System.Threading.Channels;
using Moav.Client;
using Moav.Contracts.History;
using Moav.Contracts.Identity;
using Moav.Contracts.Subscriptions;

namespace Moav.Examples.Bff.Tests.Fakes;

/// <summary>State shared by the signal and report handle doubles.</summary>
public abstract class FakeHandle<TBatch>(string id)
{
    private readonly Channel<TBatch> batches = Channel.CreateUnbounded<TBatch>();
    private int disposals;

    public event EventHandler? StatusChanged;

    public string SubscriptionId => id;

    public SubscriptionStatus Status { get; private set; } = SubscriptionStatus.Live;

    public int Disposals => Volatile.Read(ref disposals);

    /// <summary>Holds <see cref="DisposeAsync"/> open while set.</summary>
    public TaskCompletionSource? ReleaseGate { get; set; }

    public long Generation { get; protected set; } = 1;

    public Exception? Failure { get; private set; }

    public Task Completion => Task.CompletedTask;

    public long DiscardedEvents => 0;

    public int BufferCapacity => 256;

    public SubscriptionOverflowPolicy OverflowPolicy { get; protected init; } = SubscriptionOverflowPolicy.Fault;

    public long DroppedBatches { get; set; }

    public long Discontinuities => 0;

    public long LostObservations => 0;

    public DeliveryGap? LastDeliveryGap => null;

    public RecoveryOutcome? LastRecovery { get; private set; }

    public EffectiveDelivery? Effective => null;

    public void Send(TBatch batch) => Assert.True(batches.Writer.TryWrite(batch));

    public void Fail(Exception error)
    {
        Failure = error;
        batches.Writer.TryComplete(error);
        SetStatus(SubscriptionStatus.Faulted);
    }

    public void Close()
    {
        batches.Writer.TryComplete();
        SetStatus(SubscriptionStatus.Closed);
    }

    public void SetStatus(SubscriptionStatus status)
    {
        Status = status;
        StatusChanged?.Invoke(this, EventArgs.Empty);
    }

    public void CompleteRecovery(RecoveryOutcome outcome)
    {
        LastRecovery = outcome;
        SetStatus(SubscriptionStatus.Live);
    }

    public IAsyncEnumerable<TBatch> ReadAllAsync(CancellationToken cancellationToken = default) =>
        batches.Reader.ReadAllAsync(cancellationToken);

    public async ValueTask DisposeAsync()
    {
        Interlocked.Increment(ref disposals);
        batches.Writer.TryComplete();
        if (ReleaseGate is { } gate)
        {
            await gate.Task;
        }
    }
}

public sealed class FakeSignalSubscription : FakeHandle<SignalBatch>, ISignalSubscription
{
    public FakeSignalSubscription(string id, bool snapshot)
        : base(id) => Snapshot = snapshot ? NewSnapshot(1) : null;

    public IReadOnlyList<StreamKey> Streams => [];

    /// <summary>False while a restore is in flight, when the SDK handle has no acknowledgement to give.</summary>
    public bool Acknowledged { get; set; } = true;

    public SubscriptionAck Ack => Acknowledged
        ? new("session-1", Generation, SubscriptionId, 1, true, null, [])
        : throw new InvalidOperationException("The subscription has not been acknowledged.");

    public SignalSnapshot? Snapshot { get; private set; }

    public SignalBatch Batch(long sequence) => new("session-1", Generation, SubscriptionId, 1, sequence, []);

    public void Send(long sequence) => Send(Batch(sequence));

    /// <summary>A reconnect restoration: new connection generation and, optionally, a new snapshot boundary.</summary>
    public void Restore(bool snapshot = true)
    {
        Generation++;
        Acknowledged = true;
        Snapshot = snapshot ? NewSnapshot(Generation) : null;
        SetStatus(SubscriptionStatus.Live);
    }

    public Task UpdateAsync(UpdateSignalSubscriptionRequest request, CancellationToken cancellationToken = default) =>
        throw new NotSupportedException();

    private static SignalSnapshot NewSnapshot(long generation) => new("session-1", generation, 1, generation * 100, []);
}

public sealed class FakeReportSubscription : FakeHandle<ReportBatch>, IReportSubscription
{
    public FakeReportSubscription(string id, SubscriptionOverflowPolicy policy)
        : base(id) => OverflowPolicy = policy;

    public IReadOnlyList<ReportKey> Streams => [];

    public ReportSubscriptionAck Ack => new("session-1", Generation, SubscriptionId, 1, true, null, []);

    public ReportSnapshot? Snapshot { get; } = new("session-1", 1, 1, 100, []);

    public void Send(long sequence) => Send(new ReportBatch("session-1", Generation, SubscriptionId, 1, sequence, []));

    public Task UpdateAsync(UpdateReportSubscriptionRequest request, CancellationToken cancellationToken = default) =>
        throw new NotSupportedException();
}
