using System.Runtime.CompilerServices;
using System.Threading.Channels;
using Microsoft.AspNetCore.SignalR.Client;
using Moav.Contracts.Identity;
using Moav.Contracts.Observations;
using Moav.Contracts.Subscriptions;

namespace Moav.Client.Internal;

/// <summary>
/// One subscription. Created and routed before the subscribe invocation so events that precede the acknowledgement (snapshot
/// chunks, SnapshotComplete and possibly the first batches) are kept; discarded if the request is rejected.
/// </summary>
internal sealed class SignalSubscription : ISignalSubscription
{
    private readonly CommunicationClient owner;
    private readonly Channel<SignalBatch> buffer;
    private readonly Lock sync = new();
    private readonly List<CurrentSignalState> snapshotStates = [];
    private readonly TaskCompletionSource<SignalSnapshot?> snapshotReady = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private SubscriptionAck? ack;
    private SignalSnapshot? snapshot;
    private int status = (int)SubscriptionStatus.Pending;
    private long dropped;
    private long lostObservations;
    private int registered;

    public SignalSubscription(CommunicationClient owner, HubConnection connection, SubscribeSignalsRequest request, int capacity, SubscriptionOverflowPolicy policy)
    {
        this.owner = owner;
        Connection = connection;
        Request = request;
        BufferCapacity = capacity;
        OverflowPolicy = policy;
        var channelOptions = new BoundedChannelOptions(capacity)
        {
            SingleWriter = false,
            SingleReader = false,
            AllowSynchronousContinuations = false,
            FullMode = policy == SubscriptionOverflowPolicy.DropOldest ? BoundedChannelFullMode.DropOldest : BoundedChannelFullMode.Wait,
        };
        buffer = policy == SubscriptionOverflowPolicy.DropOldest
            ? Channel.CreateBounded<SignalBatch>(channelOptions, _ => Interlocked.Increment(ref dropped))
            : Channel.CreateBounded<SignalBatch>(channelOptions);

        // Observe the task so an unobserved fault never reaches TaskScheduler.UnobservedTaskException.
        _ = completion.Task.ContinueWith(static t => _ = t.Exception, CancellationToken.None, TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
        _ = snapshotReady.Task.ContinueWith(static t => _ = t.Exception, CancellationToken.None, TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
    }

    /// <summary>The hub connection the subscription was made on. Events from any other connection are ignored.</summary>
    public HubConnection Connection { get; }

    public SubscribeSignalsRequest Request { get; }

    public string SubscriptionId => Request.SubscriptionId;

    public IReadOnlyList<StreamKey> Streams => Request.Streams;

    public SubscriptionAck Ack => ack ?? throw new InvalidOperationException("The subscription has not been acknowledged.");

    public EffectiveDelivery? Effective => ack?.Effective;

    public SignalSnapshot? Snapshot => Volatile.Read(ref snapshot);

    public SubscriptionStatus Status => (SubscriptionStatus)Volatile.Read(ref status);

    public Exception? Failure { get; private set; }

    public Task Completion => completion.Task;

    public int BufferCapacity { get; }

    public SubscriptionOverflowPolicy OverflowPolicy { get; }

    public long DroppedBatches => Interlocked.Read(ref dropped);

    public long LostObservations
    {
        get
        {
            lock (sync)
            {
                return lostObservations;
            }
        }
    }

    public DeliveryGap? LastDeliveryGap { get; private set; }

    public CommunicationClient Owner => owner;

    public bool IsTerminal => Status is SubscriptionStatus.Interrupted or SubscriptionStatus.Closed or SubscriptionStatus.Faulted;

    /// <summary>Completes at SnapshotComplete (or with null when no snapshot was requested and the ack arrived).</summary>
    public Task<SignalSnapshot?> SnapshotReady => snapshotReady.Task;

    /// <summary>
    /// Records the acceptance from the <c>SubscriptionAck</c> event or the invocation result, whichever arrives first. From now
    /// on the registration must be released on the gateway. Ignored once terminal.
    /// </summary>
    public void Accept(SubscriptionAck acknowledgement)
    {
        lock (sync)
        {
            if (IsTerminal || !acknowledgement.Accepted)
            {
                return;
            }

            ack ??= acknowledgement;
            Volatile.Write(ref registered, 1);
            if (Status == SubscriptionStatus.Pending)
            {
                Volatile.Write(ref status, (int)(Request.IncludeSnapshot && snapshot is null ? SubscriptionStatus.Initializing : SubscriptionStatus.Live));
            }
        }

        if (!Request.IncludeSnapshot)
        {
            snapshotReady.TrySetResult(null);
        }
    }

    /// <summary>Records a delivery gap. Returns true when the gateway closed the subscription because of it.</summary>
    public bool OnGap(DeliveryGap gap)
    {
        lock (sync)
        {
            if (IsTerminal || !IsCurrent(gap.Generation))
            {
                return false;
            }

            LastDeliveryGap = gap;
            lostObservations += gap.Lost;
            return gap.Closed;
        }
    }

    /// <summary>Returns true exactly once if the gateway may still hold this registration, so it is released only once.</summary>
    public bool TakeRegistration() => Interlocked.Exchange(ref registered, 0) == 1;

    public void OnSnapshot(SnapshotChunk chunk)
    {
        lock (sync)
        {
            if (!IsCurrent(chunk.Generation) || snapshot is not null)
            {
                return;
            }

            snapshotStates.AddRange(chunk.States);
        }
    }

    public void OnSnapshotComplete(SnapshotComplete complete)
    {
        SignalSnapshot result;
        lock (sync)
        {
            if (!IsCurrent(complete.Generation) || snapshot is not null)
            {
                return;
            }

            result = new SignalSnapshot(complete.GatewaySessionId, complete.Generation, complete.SubscriptionRevision, complete.BoundarySequence, [.. snapshotStates]);
            snapshotStates.Clear();
            Volatile.Write(ref snapshot, result);
            if (Status == SubscriptionStatus.Initializing)
            {
                Volatile.Write(ref status, (int)SubscriptionStatus.Live);
            }
        }

        snapshotReady.TrySetResult(result);
    }

    public void OnBatch(SignalBatch batch)
    {
        if (IsTerminal || !IsCurrent(batch.Generation))
        {
            return;
        }

        // Never blocks the connection's receive loop: DropOldest always succeeds; Fault fails the handle when full.
        if (!buffer.Writer.TryWrite(batch) && OverflowPolicy == SubscriptionOverflowPolicy.Fault && !IsTerminal)
        {
            owner.OnSubscriptionOverflow(this);
        }
    }

    public async IAsyncEnumerable<SignalBatch> ReadAllAsync([EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var reader = buffer.Reader;
        while (await reader.WaitToReadAsync(cancellationToken).ConfigureAwait(false))
        {
            while (reader.TryRead(out var batch))
            {
                yield return batch;
            }
        }
    }

    /// <summary>Moves to a terminal status once. Returns false when already terminal.</summary>
    public bool Terminate(SubscriptionStatus terminal, Exception? error)
    {
        lock (sync)
        {
            if (IsTerminal)
            {
                return false;
            }

            Failure = error;
            Volatile.Write(ref status, (int)terminal);
        }

        buffer.Writer.TryComplete(error);
        if (error is null)
        {
            completion.TrySetResult();
            snapshotReady.TrySetException(new MoavSubscriptionException(SubscriptionId, MoavSubscriptionException.ClosedCode, $"Subscription '{SubscriptionId}' was closed."));
        }
        else
        {
            completion.TrySetException(error);
            snapshotReady.TrySetException(error);
        }

        return true;
    }

    public ValueTask DisposeAsync() => owner.ReleaseAsync(this, throwOnError: false, CancellationToken.None);

    // Events of a different connection generation (never expected on one connection) are stale and ignored.
    private bool IsCurrent(long generation) => ack is null || ack.Generation == generation;
}
