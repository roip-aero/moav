using System.Runtime.CompilerServices;
using System.Threading.Channels;
using Microsoft.AspNetCore.SignalR.Client;
using Moav.Contracts.Identity;
using Moav.Contracts.Observations;
using Moav.Contracts.Subscriptions;

namespace Moav.Client.Internal;

/// <summary>
/// One subscription. Created and routed before the subscribe invocation. State is driven only by hub events: the
/// <c>SubscriptionAck</c> event accepts it, and the invocation result only confirms (<see cref="ConfirmAsync"/>) or rejects.
/// Every event is validated against the accepted acknowledgement (gateway session, connection generation, subscription ID and
/// revision); events that arrive before it are held, bounded, and validated once it is known. A snapshot is published only when
/// it holds exactly one state for every selected stream. Protocol violations are reported to the owner, which faults and
/// releases the subscription. All state changes happen under one lock.
/// </summary>
internal sealed partial class SignalSubscription : ISignalSubscription, IReportSubscription
{
    /// <summary>Upper bound of events held before the acknowledgement, in addition to the batch buffer capacity.</summary>
    internal const int MaxEarlyEvents = 1024;

    private readonly CommunicationClient owner;
    private readonly Channel<object> buffer;
    private readonly Lock sync = new();
    private readonly HashSet<StreamKey> selected;
    private readonly List<object> early = [];
    private readonly List<CurrentSignalState> snapshotStates = [];
    private readonly HashSet<StreamKey> snapshotStreams = [];
    private TaskCompletionSource acknowledged = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private TaskCompletionSource<SignalSnapshot?> snapshotReady = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private SubscriptionAck? ack;
    private SubscriptionAck? eventAck;
    private string? violation;
    private int violationReported;
    private SignalSnapshot? snapshot;
    private long? boundary;
    private long discontinuities;
    private long lastBatchSequence;
    private int status = (int)SubscriptionStatus.Pending;
    private long dropped;
    private long discarded;
    private long lostObservations;
    private int registered;
    private TaskCompletionSource? invocation;
    private Task? cleanup;

    public SignalSubscription(CommunicationClient owner, HubConnection connection, long epoch, SubscribeSignalsRequest request, int capacity, SubscriptionOverflowPolicy policy)
    {
        this.owner = owner;
        Connection = connection;
        TransportId = connection.ConnectionId;
        Epoch = epoch;
        Request = request;
        BufferCapacity = capacity;
        OverflowPolicy = policy;
        selected = [.. request.Streams];
        expected = [.. selected];
        var channelOptions = new BoundedChannelOptions(capacity)
        {
            SingleWriter = false,
            SingleReader = false,
            AllowSynchronousContinuations = false,
            FullMode = policy == SubscriptionOverflowPolicy.DropOldest ? BoundedChannelFullMode.DropOldest : BoundedChannelFullMode.Wait,
        };
        buffer = policy == SubscriptionOverflowPolicy.DropOldest
            ? Channel.CreateBounded<object>(channelOptions, _ => Interlocked.Increment(ref dropped))
            : Channel.CreateBounded<object>(channelOptions);

        // Observe the tasks so an unobserved fault never reaches TaskScheduler.UnobservedTaskException.
        _ = completion.Task.ContinueWith(static t => _ = t.Exception, CancellationToken.None, TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
        _ = snapshotReady.Task.ContinueWith(static t => _ = t.Exception, CancellationToken.None, TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
    }

    public event EventHandler? StatusChanged;

    /// <summary>The hub connection the subscription was made on.</summary>
    public HubConnection Connection { get; }

    public string? TransportId { get; private set; }

    // Each attempt has its own identity, independent of the caller's reusable subscription ID.
    public string WireId { get; private set; } = Guid.NewGuid().ToString("N");

    /// <summary>Connection epoch (the client increments it on every connection loss) the subscription belongs to.</summary>
    public long Epoch { get; private set; }

    /// <summary>Completes once the subscribe operation settles, including its snapshot wait.</summary>
    public Task InvocationSettled => Volatile.Read(ref invocation)?.Task ?? Task.CompletedTask;

    /// <summary>The subscribe invocation is about to be sent: releases wait until <see cref="EndInvocation"/>.</summary>
    public void BeginInvocation() => Volatile.Write(ref invocation, new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously));

    /// <summary>The subscribe invocation's outcome (and whether the gateway may hold the registration) is settled.</summary>
    public void EndInvocation() => Volatile.Read(ref invocation)?.TrySetResult();

    public SubscribeSignalsRequest Request { get; private set; }

    public CommunicationClient Owner => owner;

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

    public long Discontinuities => Interlocked.Read(ref discontinuities);

    public long DroppedBatches => Interlocked.Read(ref dropped);

    public long DiscardedEvents => Interlocked.Read(ref discarded);

    public long LostObservations => Interlocked.Read(ref lostObservations);

    public DeliveryGap? LastDeliveryGap { get; private set; }

    public bool IsTerminal => Status is SubscriptionStatus.Closed or SubscriptionStatus.Faulted;

    /// <summary>Completes at SnapshotComplete (with null when no snapshot was requested and the acknowledgement arrived).</summary>
    public Task<SignalSnapshot?> SnapshotReady => snapshotReady.Task;

    /// <summary>The shared gateway release of this subscription, once started.</summary>
    public Task? Cleanup => Volatile.Read(ref cleanup);

    /// <summary>Installs <paramref name="candidate"/> as the release task unless one exists; returns the winner.</summary>
    public Task SetCleanup(Task candidate) => Interlocked.CompareExchange(ref cleanup, candidate, null) ?? candidate;

    /// <summary>The first <c>SubscriptionAck</c> event for this subscription ID (accepted or not), if any.</summary>
    public SubscriptionAck? EventAck
    {
        get
        {
            lock (sync)
            {
                return eventAck;
            }
        }
    }

    /// <summary>
    /// Applies a <c>SubscriptionAck</c> event, then validates and applies held events. A repeated event must carry the same
    /// identity. Returns false when it does not belong to this subscription, is not accepted, or contradicts the first one.
    /// </summary>
    public bool Accept(SubscriptionAck acknowledgement)
    {
        var changed = false;
        lock (sync)
        {
            if (!string.Equals(acknowledgement.SubscriptionId, SubscriptionId, StringComparison.Ordinal))
            {
                Interlocked.Increment(ref discarded);
                return false;
            }

            if (replacement is { } next && ack is { } current && acknowledgement.Accepted &&
                acknowledgement.Generation == current.Generation && acknowledgement.GatewaySessionId == current.GatewaySessionId &&
                acknowledgement.Revision == current.Revision + 1)
            {
                ResetRevision(next, updating: true);
                replacement = null;
            }

            eventAck ??= acknowledgement;
            acknowledged.TrySetResult();
            if (!acknowledgement.Accepted)
            {
                Interlocked.Increment(ref discarded);
                return false;
            }

            if (ack is not null)
            {
                var same = string.Equals(ack.GatewaySessionId, acknowledgement.GatewaySessionId, StringComparison.Ordinal)
                    && ack.Generation == acknowledgement.Generation
                    && ack.Revision == acknowledgement.Revision;
                if (!same)
                {
                    Interlocked.Increment(ref discarded);
                }

                return same;
            }

            if (IsTerminal || Status == SubscriptionStatus.Interrupted)
            {
                return true;
            }

            ack = acknowledgement;
            Volatile.Write(ref registered, 1);
            changed = SetStatus(Request.IncludeSnapshot ? SubscriptionStatus.Initializing : SubscriptionStatus.Live);
            if (!Request.IncludeSnapshot)
            {
                snapshotReady.TrySetResult(null);
            }

            var held = early.ToArray();
            early.Clear();
            foreach (var item in held)
            {
                if (violation is not null)
                {
                    break;
                }

                switch (item)
                {
                    case ReportSnapshotChunk reports:
                        ApplyReports(reports);
                        break;
                    case ReportBatch reportBatch:
                        ApplyReports(reportBatch);
                        break;
                    case SnapshotChunk chunk:
                        ApplySnapshot(chunk);
                        break;
                    case SnapshotComplete complete:
                        changed |= ApplySnapshotComplete(complete);
                        break;
                    case SignalBatch batch:
                        ApplyBatch(batch);
                        break;
                    case DeliveryGap gap:
                        if (ApplyGap(gap))
                        {
                            return true;
                        }

                        break;
                }
            }
        }

        if (changed)
        {
            RaiseStatusChanged();
        }

        ReportViolation();
        return true;
    }

    /// <summary>
    /// Confirms the accepted invocation <paramref name="result"/> against the <c>SubscriptionAck</c> event, waiting up to
    /// <paramref name="timeout"/> for an event that has not arrived yet. Returns null when they agree (or the handle ended while
    /// waiting), otherwise the protocol violation. Caller cancellation throws <see cref="OperationCanceledException"/>.
    /// </summary>
    public async Task<string?> ConfirmAsync(SubscriptionAck result, TimeSpan timeout, TimeProvider time, CancellationToken cancellationToken)
    {
        try
        {
            await acknowledged.Task.WaitAsync(timeout, time, cancellationToken).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            return $"the gateway accepted subscription '{SubscriptionId}' but sent no SubscriptionAck event within {timeout}";
        }

        SubscriptionAck? received;
        lock (sync)
        {
            received = eventAck;
        }

        if (received is null)
        {
            // Ended (closed, faulted or interrupted) before any acknowledgement; the caller reports the handle's outcome.
            return null;
        }

        var contradictions = new List<string>();
        if (!string.Equals(received.SubscriptionId, result.SubscriptionId, StringComparison.Ordinal))
        {
            contradictions.Add($"subscriptionId {received.SubscriptionId} vs {result.SubscriptionId}");
        }

        if (!string.Equals(received.GatewaySessionId, result.GatewaySessionId, StringComparison.Ordinal))
        {
            contradictions.Add($"gatewaySessionId {received.GatewaySessionId} vs {result.GatewaySessionId}");
        }

        if (received.Generation != result.Generation)
        {
            contradictions.Add($"generation {received.Generation} vs {result.Generation}");
        }

        if (received.Revision != result.Revision)
        {
            contradictions.Add($"revision {received.Revision} vs {result.Revision}");
        }

        if (received.Accepted != result.Accepted)
        {
            contradictions.Add($"accepted {received.Accepted} vs {result.Accepted}");
        }

        // The result repeats the acknowledgement payload: compare the rest by value too.
        if (!Equals(received.Effective, result.Effective))
        {
            contradictions.Add($"effective {Describe(received.Effective)} vs {Describe(result.Effective)}");
        }

        if (!(received.Rejections ?? []).SequenceEqual(result.Rejections ?? []))
        {
            contradictions.Add($"rejections ({received.Rejections?.Count ?? 0}) vs ({result.Rejections?.Count ?? 0})");
        }

        return contradictions.Count == 0
            ? null
            : $"the SubscriptionAck event of subscription '{SubscriptionId}' contradicts the invocation result ({string.Join(", ", contradictions)})";
    }

    /// <summary>Marks that the gateway may hold the registration (an invocation whose outcome is unknown).</summary>
    public void MarkPossiblyRegistered() => Volatile.Write(ref registered, 1);

    /// <summary>Returns true exactly once if the gateway may still hold this registration, so it is released only once.</summary>
    public bool TakeRegistration() => Interlocked.Exchange(ref registered, 0) == 1;

    public void OnSnapshot(SnapshotChunk chunk)
    {
        lock (sync)
        {
            if (Hold(chunk))
            {
                return;
            }

            ApplySnapshot(chunk);
        }

        ReportViolation();
    }

    public void OnSnapshotComplete(SnapshotComplete complete)
    {
        bool changed;
        lock (sync)
        {
            if (Hold(complete))
            {
                return;
            }

            changed = ApplySnapshotComplete(complete);
        }

        if (changed)
        {
            RaiseStatusChanged();
        }

        ReportViolation();
    }

    public void OnBatch(SignalBatch batch)
    {
        lock (sync)
        {
            if (Hold(batch))
            {
                return;
            }

            ApplyBatch(batch);
        }

        ReportViolation();
    }

    /// <summary>Records a delivery gap. Returns true when the gap terminated the handle.</summary>
    public bool OnGap(DeliveryGap gap)
    {
        lock (sync)
        {
            return !Hold(gap) && ApplyGap(gap);
        }
    }

    public async IAsyncEnumerable<SignalBatch> ReadAllAsync([EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var reader = buffer.Reader;
        while (await reader.WaitToReadAsync(cancellationToken).ConfigureAwait(false))
        {
            // A continuously filled buffer must not delay cancellation: check before every batch.
            cancellationToken.ThrowIfCancellationRequested();
            while (reader.TryRead(out var batch))
            {
                yield return (SignalBatch)batch;
                cancellationToken.ThrowIfCancellationRequested();
            }
        }
    }

    /// <summary>
    /// The connection was lost and the gateway released the subscription with it. Not terminal: buffered batches stay readable
    /// and the outcome is decided when reconnect completes or the client stops. Returns false when already terminal.
    /// </summary>
    public bool Interrupt(Exception cause, long throughEpoch = long.MaxValue)
    {
        lock (sync)
        {
            if (Epoch > throughEpoch || IsTerminal || Status == SubscriptionStatus.Interrupted)
            {
                return false;
            }

            Volatile.Write(ref registered, 0);
            Failure = cause;
            interruptedAt ??= owner.Clock.GetUtcNow();
            SetStatus(SubscriptionStatus.Interrupted);
            early.Clear();
        }

        acknowledged.TrySetResult();
        snapshotReady.TrySetException(cause);
        RaiseStatusChanged();
        return true;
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
            SetStatus(terminal);
            early.Clear();
            pendingLive.Clear();
            recent.Clear();
            seen.Clear();
        }

        acknowledged.TrySetResult();
        Ended.Cancel();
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

        RaiseStatusChanged();
        return true;
    }

    public ValueTask DisposeAsync() => owner.DisposeSubscriptionAsync(this);

    private static string Describe(EffectiveDelivery? effective) =>
        effective is null ? "none" : $"{effective.Delivery}/{effective.IntervalMs?.ToString(System.Globalization.CultureInfo.InvariantCulture) ?? "-"}/{effective.QualityPolicy}/{effective.IncludeSnapshot}";

    private void ReportViolation()
    {
        string? found;
        lock (sync)
        {
            found = violation;
        }

        if (found is not null && Interlocked.Exchange(ref violationReported, 1) == 0)
        {
            owner.OnProtocolViolation(this, found);
        }
    }

    private bool SetStatus(SubscriptionStatus next) => (SubscriptionStatus)Interlocked.Exchange(ref status, (int)next) != next;

    private void RaiseStatusChanged()
    {
        if (StatusChanged is { } handler)
        {
            ThreadPool.QueueUserWorkItem(_ =>
            {
                foreach (EventHandler subscriber in handler.GetInvocationList())
                {
                    try
                    {
                        subscriber(this, EventArgs.Empty);
                    }
                    catch (Exception error)
                    {
                        try
                        {
                            owner.LogStatusHandlerFailure(SubscriptionId, WireId, error);
                        }
                        catch (Exception)
                        {
                            // A failed sink must not escape the thread pool or skip the remaining handlers.
                        }
                    }
                }
            });
        }
    }

    /// <summary>
    /// True when the event was consumed without being applied: held until the acknowledgement, or discarded because the handle
    /// no longer receives.
    /// </summary>
    private bool Hold(object item)
    {
        if (IsTerminal || Status == SubscriptionStatus.Interrupted)
        {
            Interlocked.Increment(ref discarded);
            return true;
        }

        if (ack is not null)
        {
            return false;
        }

        if (early.Count >= MaxEarlyEvents + BufferCapacity)
        {
            Interlocked.Increment(ref discarded);
            owner.OnSubscriptionOverflow(this);
            return true;
        }

        early.Add(item);
        return true;
    }

    private bool Matches(string gatewaySessionId, long generation, string subscriptionId, int revision)
    {
        var matches = ack is not null
            && string.Equals(gatewaySessionId, ack.GatewaySessionId, StringComparison.Ordinal)
            && generation == ack.Generation
            && string.Equals(subscriptionId, SubscriptionId, StringComparison.Ordinal)
            && revision == ack.Revision;
        if (!matches)
        {
            Interlocked.Increment(ref discarded);
        }

        return matches;
    }

    private bool ValidSnapshotObservation(SignalObservation? observation, StreamKey stream, long limit) =>
        owner.Observations.IsValidStateObservation(observation, stream, Ack.GatewaySessionId, limit);

    private void ApplySnapshot(SnapshotChunk chunk)
    {
        if (!Matches(chunk.GatewaySessionId, chunk.Generation, chunk.SubscriptionId, chunk.SubscriptionRevision))
        {
            return;
        }

        // All chunks of one snapshot share one boundary; nothing follows SnapshotComplete.
        if (!Request.IncludeSnapshot || snapshot is not null || (boundary is { } known && known != chunk.BoundarySequence))
        {
            Interlocked.Increment(ref discarded);
            return;
        }

        boundary = chunk.BoundarySequence;
        foreach (var state in chunk.States)
        {
            if (state is null)
            {
                violation ??= "the snapshot contains a null state";
                return;
            }

            var stream = new StreamKey(state.ProviderId, state.EntityId, state.SignalId);
            if (!expected.Contains(stream))
            {
                violation ??= $"the snapshot of subscription '{SubscriptionId}' contains a state for {stream}, which is not selected";
            }
            else if (!ValidSnapshotObservation(state.Latest, stream, chunk.BoundarySequence)
                || !ValidSnapshotObservation(state.LastValid, stream, chunk.BoundarySequence))
            {
                violation ??= $"a snapshot observation for {stream} has an invalid session, stream, value or ingestion sequence";
            }
            else if (!snapshotStreams.Add(stream))
            {
                violation ??= $"the snapshot of subscription '{SubscriptionId}' contains more than one state for {stream}";
            }
            else
            {
                snapshotStates.Add(state);
            }
        }
    }

    private bool ApplySnapshotComplete(SnapshotComplete complete)
    {
        if (!Matches(complete.GatewaySessionId, complete.Generation, complete.SubscriptionId, complete.SubscriptionRevision))
        {
            return false;
        }

        if (!Request.IncludeSnapshot || snapshot is not null || (boundary is { } known && known != complete.BoundarySequence))
        {
            Interlocked.Increment(ref discarded);
            return false;
        }

        if (violation is not null)
        {
            return false;
        }

        // The gateway sends one state per selected stream, absent ones included (Latest null, freshness neverReceived).
        if (snapshotStreams.Count != expected.Count)
        {
            var missing = string.Join(", ", expected.Where(stream => !snapshotStreams.Contains(stream)));
            violation = $"the snapshot of subscription '{SubscriptionId}' has no state for {missing}";
            return false;
        }

        if (Reports)
        {
            ReportSnapshot = new(complete.GatewaySessionId, complete.Generation, complete.SubscriptionRevision, complete.BoundarySequence, [.. reportStates]);
            reportStates.Clear();
        }

        var result = new SignalSnapshot(complete.GatewaySessionId, complete.Generation, complete.SubscriptionRevision, complete.BoundarySequence, [.. snapshotStates]);
        snapshotStates.Clear();
        boundary = complete.BoundarySequence;
        Volatile.Write(ref snapshot, result);
        // Before the handle turns live, so a sink never reports live state it has not received.
        Sink?.Invoke(result);
        snapshotReady.TrySetResult(result);
        return SetStatus(scanning ? SubscriptionStatus.Recovering : SubscriptionStatus.Live);
    }

    private void ApplyBatch(SignalBatch batch)
    {
        if (!Matches(batch.GatewaySessionId, batch.Generation, batch.SubscriptionId, batch.SubscriptionRevision))
        {
            return;
        }

        // Batches follow SnapshotComplete, increase in sequence, and carry only selected streams.
        if ((Request.IncludeSnapshot && snapshot is null) || batch.BatchSequence <= lastBatchSequence)
        {
            Interlocked.Increment(ref discarded);
            return;
        }

        if (batch.Observations.Any(o => o is null || o.GatewaySessionId != Ack.GatewaySessionId
            || !selected.Contains(new StreamKey(o.ProviderId, o.EntityId, o.SignalId))
            || o.IngestionSequence <= boundary || !owner.Observations.IsValid(o)))
        {
            violation ??= $"batch {batch.BatchSequence} contains an observation with an invalid session, stream, value or ingestion sequence";
            return;
        }

        AdvanceSequence(batch.BatchSequence);

        // Never blocks the receive loop: DropOldest always succeeds; Fault fails the handle when full.
        if (!IsTerminal && !Receive(batch))
        {
            owner.OnSubscriptionOverflow(this);
        }
    }

    private void AdvanceSequence(long sequence)
    {
        if (sequence - lastBatchSequence > 1)
        {
            Interlocked.Increment(ref discontinuities);
            NoteLoss();
        }
        lastBatchSequence = sequence;
    }

    private bool ApplyGap(DeliveryGap gap)
    {
        if (!Matches(gap.GatewaySessionId, gap.Generation, gap.SubscriptionId, gap.SubscriptionRevision))
        {
            return false;
        }

        LastDeliveryGap = gap;
        NoteLoss();
        Interlocked.Add(ref lostObservations, gap.Lost);
        if (gap.Closed && replacement is not null)
        {
            return true;
        }

        if (gap.Closed)
        {
            // Terminate under the same lock as recording the gap so Interrupt cannot win SnapshotReady.
            owner.OnGatewayClosedSubscription(this, gap);
        }

        else
        {
            owner.OnProtocolViolation(this, "a delivery gap must close the subscription");
        }

        return true;
    }
}
