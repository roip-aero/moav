using System.Collections.Concurrent;
using System.Threading.Channels;
using Moav.Application.Catalog;
using Moav.Application.Requests.Abstractions;
using Moav.Contracts.Requests;
using Moav.Domain.Requests;
using Moav.Provider.Abstractions;

namespace Moav.Application.Requests.Execution;

/// <summary>
/// Executes committed work with bounded workers and concurrency groups, enforces deadlines and cancellation, and reconciles
/// the ledger after a restart. The ledger is the only queue: work is eligible only once it is committed as Accepted, and is
/// committed as Running before the provider sees it. Exactly one dispatcher serves a ledger (ADR-001).
/// </summary>
public sealed partial class RequestDispatcher : IAsyncDisposable
{
    private const int PageSize = 200;
    private static readonly TimeSpan RetryDelay = TimeSpan.FromSeconds(1);

    private readonly IRequestLedger ledger;
    private readonly CompiledCatalog catalog;
    private readonly IOperationExecutor? executor;
    private readonly string adapterInstanceId;
    private readonly TimeProvider time;
    private readonly IRequestNotifications notifications;
    private readonly Action<Exception>? onFault;

    private readonly Lock sync = new();
    private readonly Dictionary<string, Execution> executions = new(StringComparer.Ordinal);

    // Outcomes observed while the ledger could not store them; the next pass writes them.
    private readonly ConcurrentDictionary<string, Func<Task>> unwritten = new(StringComparer.Ordinal);
    private readonly SemaphoreSlim passGate = new(1, 1);
    private readonly Channel<bool> wake = Channel.CreateBounded<bool>(
        new BoundedChannelOptions(1) { FullMode = BoundedChannelFullMode.DropWrite });
    private readonly CancellationTokenSource stopLoop = new();
    private readonly ITimer wakeTimer;
    private Task loop = Task.CompletedTask;
    private volatile bool stopping;

    /// <summary>Creates a stopped dispatcher.</summary>
    /// <param name="ledger">The durable ledger.</param>
    /// <param name="catalog">The registered operations.</param>
    /// <param name="executor">The provider's operation port; null when it has none.</param>
    /// <param name="adapterInstanceId">Work accepted by another adapter is incompatible.</param>
    /// <param name="time">Clock and timers.</param>
    /// <param name="notifications">Receives committed revisions.</param>
    /// <param name="options">Ceilings; null uses the defaults.</param>
    /// <param name="onFault">Observes failures that are retried or cannot be returned to a caller.</param>
    public RequestDispatcher(
        IRequestLedger ledger,
        CompiledCatalog catalog,
        IOperationExecutor? executor,
        string adapterInstanceId,
        TimeProvider time,
        IRequestNotifications notifications,
        RequestExecutionOptions? options = null,
        Action<Exception>? onFault = null)
    {
        ArgumentNullException.ThrowIfNull(ledger);
        ArgumentNullException.ThrowIfNull(catalog);
        ArgumentException.ThrowIfNullOrEmpty(adapterInstanceId);
        ArgumentNullException.ThrowIfNull(time);
        ArgumentNullException.ThrowIfNull(notifications);
        Options = options ?? new RequestExecutionOptions();
        Options.Validate();
        this.ledger = ledger;
        this.catalog = catalog;
        this.executor = executor;
        this.adapterInstanceId = adapterInstanceId;
        this.time = time;
        this.notifications = notifications;
        this.onFault = onFault;
        wakeTimer = time.CreateTimer(_ => Signal(), null, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
    }

    /// <summary>The ceilings in effect.</summary>
    public RequestExecutionOptions Options { get; }

    /// <summary>Occupied workers, including handlers that outlive their terminal request.</summary>
    public int ActiveExecutions
    {
        get
        {
            lock (sync)
            {
                return executions.Count;
            }
        }
    }

    /// <summary>
    /// Reconciles unresolved work without executing anything: Running and CancellationRequested records that this instance is
    /// not executing become Indeterminate, overdue Accepted work times out and incompatible work fails. Idempotent.
    /// </summary>
    /// <exception cref="RequestLedgerUnavailableException">The ledger failed; call again.</exception>
    public async Task RecoverAsync(CancellationToken cancellationToken)
    {
        await passGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            foreach (var request in await ReadUnresolvedAsync(cancellationToken).ConfigureAwait(false))
            {
                await ReconcileAsync(request, cancellationToken).ConfigureAwait(false);
            }
        }
        finally
        {
            passGate.Release();
        }
    }

    /// <summary>Recovers, then dispatches until <see cref="StopAsync"/>.</summary>
    public async Task StartAsync(CancellationToken cancellationToken)
    {
        await RecoverAsync(cancellationToken).ConfigureAwait(false);
        loop = Task.Run(RunLoopAsync, CancellationToken.None);
        Signal();
    }

    /// <summary>Wakes dispatch. Call after committing new work.</summary>
    public void Signal() => wake.Writer.TryWrite(true);

    /// <summary>
    /// Cancels queued work immediately and asks cancellable running work to stop. A cancellation requested here is confirmed
    /// only when the handler acknowledges it.
    /// </summary>
    public async Task<CancellationOutcome> CancelAsync(string requestId, CancellationToken cancellationToken)
    {
        Execution? execution;
        lock (sync)
        {
            executions.TryGetValue(requestId, out execution);
        }

        var disposition = CancellationDisposition.Unchanged;
        Applied applied;
        if (execution is not null)
        {
            await execution.Writes.WaitAsync(cancellationToken).ConfigureAwait(false);
        }

        try
        {
            applied = await ApplyAsync(requestId, current =>
            {
                var now = time.GetUtcNow();
                var status = current.Detail.Status;
                disposition = CancellationDisposition.Unchanged;
                if (status is not (RequestStatus.Accepted or RequestStatus.Running))
                {
                    return null;
                }

                if (status == RequestStatus.Running && !current.Context.Cancellable)
                {
                    disposition = CancellationDisposition.NotCancellable;
                    return null;
                }

                disposition = CancellationDisposition.Accepted;
                return now >= DeadlineOf(current) ? ExecutionOutcomes.TimedOut(current, now)
                    : ExecutionOutcomes.Move(
                        current, status == RequestStatus.Accepted ? RequestStatus.Cancelled : RequestStatus.CancellationRequested, now);
            }, cancellationToken, execution).ConfigureAwait(false);
        }
        finally
        {
            execution?.Writes.Release();
        }

        if (applied.Request is null)
        {
            return new CancellationOutcome(CancellationDisposition.NotFound);
        }

        if (applied.Committed)
        {
            // Looked up again: dispatch may have won the race since the first lookup. Signalled only after the commit, so an
            // acknowledgement always finds CancellationRequested.
            lock (sync)
            {
                executions.TryGetValue(requestId, out execution);
            }

            if (execution is not null)
            {
                _ = CancelHandlerAsync(execution);
            }

            Signal();
        }

        return new CancellationOutcome(disposition, applied.Request);
    }

    private async Task CancelHandlerAsync(Execution execution)
    {
        try
        {
            await execution.Cancellation.CancelAsync().ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            onFault?.Invoke(exception);
        }
    }

    /// <summary>Closes scheduling synchronously, before provider shutdown or any asynchronous drain.</summary>
    public void BeginShutdown()
    {
        lock (sync)
        {
            stopping = true;
        }

        Signal();
    }

    /// <summary>
    /// Stops dispatching, signals every handler and waits until they exit or <paramref name="cancellationToken"/> is
    /// cancelled. Work still unresolved afterwards is reconciled by the next start.
    /// </summary>
    public async Task StopAsync(CancellationToken cancellationToken)
    {
        BeginShutdown();
        await stopLoop.CancelAsync().ConfigureAwait(false);
        Execution[] active;
        lock (sync)
        {
            active = [.. executions.Values];
        }

        foreach (var execution in active)
        {
            _ = CancelHandlerAsync(execution);
        }

        try
        {
            await Task.WhenAll([loop, .. active.Select(e => e.Exited.Task)]).WaitAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // Handlers that ignore cancellation are abandoned.
        }
    }

    /// <summary>Stops without waiting for handlers. Call <see cref="StopAsync"/> first to drain them.</summary>
    public async ValueTask DisposeAsync()
    {
        await StopAsync(new CancellationToken(canceled: true)).ConfigureAwait(false);
        await wakeTimer.DisposeAsync().ConfigureAwait(false);
    }

    /// <summary>
    /// One scheduling pass: stores unwritten outcomes, reconciles stale records and starts eligible work in acceptance order.
    /// </summary>
    internal async Task DispatchAsync(CancellationToken cancellationToken)
    {
        await passGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            DateTimeOffset? nextWake = null;
            var retry = false;
            foreach (var entry in unwritten)
            {
                try
                {
                    await entry.Value().ConfigureAwait(false);
                    // Keeps an outcome that replaced this one meanwhile.
                    unwritten.TryRemove(entry);
                }
                catch (Exception exception) when (exception is not OperationCanceledException)
                {
                    onFault?.Invoke(exception);
                    retry = true;
                }
            }

            // Groups whose head could not start; later members must not overtake it.
            var blocked = new HashSet<string>(StringComparer.Ordinal);
            foreach (var request in await ReadUnresolvedAsync(cancellationToken).ConfigureAwait(false))
            {
                var key = request.Context.ConcurrencyKey;
                try
                {
                    if (await ReconcileAsync(request, cancellationToken).ConfigureAwait(false) is not { } plan)
                    {
                        continue;
                    }

                    if (!blocked.Contains(key) && await TryStartAsync(request, plan, cancellationToken).ConfigureAwait(false))
                    {
                        continue;
                    }
                }
                catch (Exception exception) when (exception is not OperationCanceledException)
                {
                    onFault?.Invoke(exception);
                    retry = true;
                    // Avoid polling a busy ledger every millisecond for an already overdue request.
                    if (DeadlineOf(request) <= time.GetUtcNow())
                    {
                        blocked.Add(key);
                        continue;
                    }
                }

                blocked.Add(key);
                var deadline = DeadlineOf(request);
                if (request.Detail.Status == RequestStatus.Accepted &&
                    (nextWake is null || deadline < nextWake))
                {
                    nextWake = deadline;
                }
            }

            ScheduleWake(nextWake, retry);
        }
        finally
        {
            passGate.Release();
        }
    }

    private async Task RunLoopAsync()
    {
        while (!stopping)
        {
            try
            {
                await wake.Reader.ReadAsync(stopLoop.Token).ConfigureAwait(false);
                if (stopping)
                {
                    return;
                }

                await DispatchAsync(stopLoop.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (stopping)
            {
                return;
            }
            catch (Exception exception)
            {
                onFault?.Invoke(exception);
                ScheduleWake(null, retry: true);
            }
        }
    }

    private void ScheduleWake(DateTimeOffset? deadline, bool retry)
    {
        var now = time.GetUtcNow();
        if (retry && (deadline is null || deadline > now + RetryDelay))
        {
            deadline = now + RetryDelay;
        }

        var due = deadline is { } at ? TimeSpan.FromTicks(Math.Max((at - now).Ticks, TimeSpan.TicksPerMillisecond)) : Timeout.InfiniteTimeSpan;
        wakeTimer.Change(due, Timeout.InfiniteTimeSpan);
    }

    private async Task<List<StoredRequest>> ReadUnresolvedAsync(CancellationToken cancellationToken)
    {
        var all = new List<StoredRequest>();
        long after = 0;
        while (true)
        {
            var page = await ledger.ReadUnresolvedAsync(after, PageSize, cancellationToken).ConfigureAwait(false);
            all.AddRange(page);
            if (page.Length < PageSize)
            {
                return all;
            }

            after = page[^1].Sequence;
        }
    }

    /// <summary>Resolves a record that must not execute. Returns the plan of queued work that may still start.</summary>
    private async Task<OperationPlan?> ReconcileAsync(StoredRequest request, CancellationToken cancellationToken)
    {
        var requestId = request.Detail.RequestId;
        lock (sync)
        {
            if (executions.ContainsKey(requestId))
            {
                return null;
            }
        }

        if (unwritten.ContainsKey(requestId))
        {
            return null;
        }

        var plan = CompatiblePlan(request);
        if (request.Detail.Status == RequestStatus.Accepted && plan is not null && time.GetUtcNow() < DeadlineOf(request))
        {
            return plan;
        }

        await ApplyAsync(requestId, current =>
        {
            var now = time.GetUtcNow();
            return current.Detail.Status switch
            {
                RequestStatus.Running or RequestStatus.CancellationRequested => ExecutionOutcomes.Indeterminate(current, now),
                RequestStatus.Accepted when now >= DeadlineOf(current) => ExecutionOutcomes.TimedOut(current, now),
                RequestStatus.Accepted when plan is null => ExecutionOutcomes.Incompatible(current, now),
                _ => null,
            };
        }, cancellationToken).ConfigureAwait(false);
        return null;
    }

    private OperationPlan? CompatiblePlan(StoredRequest request)
    {
        var detail = request.Detail;
        return executor is not null
            && request.Context.AdapterInstanceId == adapterInstanceId
            && catalog.TryGetOperation(detail.ProviderId, detail.OperationId, out var plan)
            && plan.Descriptor.Version == detail.OperationVersion
            && plan.Fingerprint == request.Context.OperationFingerprint
            && catalog.CheckOperationTarget(plan, detail.EntityId) is null
                ? plan
                : null;
    }

    private static DateTimeOffset DeadlineOf(StoredRequest request)
    {
        var ceiling = request.Detail.AcceptedAt + RequestDeadlines.Maximum;
        return request.Detail.Deadline < ceiling ? request.Detail.Deadline : ceiling;
    }

    private DateTimeOffset RevisionTime(StoredRequest current)
    {
        var now = time.GetUtcNow();
        return now < current.Detail.UpdatedAt ? current.Detail.UpdatedAt : now;
    }

    /// <summary>Writes the transition chosen for the current state, deciding again whenever another writer got there first.</summary>
    private async Task<Applied> ApplyAsync(
        string requestId, Func<StoredRequest, RequestTransition?> decide, CancellationToken cancellationToken, Execution? execution = null)
    {
        while (true)
        {
            var current = await ledger.GetAsync(requestId, cancellationToken).ConfigureAwait(false);
            if (current is null || RequestLifecycle.IsTerminal(current.Detail.Status) || decide(current) is not { } transition)
            {
                return new Applied(false, current);
            }

            // The ledger accepts progress only before terminal state. Persist the reserved final
            // update under the same write gate, then decide again against its committed revision.
            if (RequestLifecycle.IsTerminal(transition.Status) && execution?.CloseProgress() is { } progress)
            {
                await WriteProgressAsync(requestId, progress).ConfigureAwait(false);
                execution.ConfirmProgress(progress);
                continue;
            }

            if (transition.OccurredAt < current.Detail.UpdatedAt)
            {
                transition = transition with { OccurredAt = current.Detail.UpdatedAt };
            }

            var result = await ledger.TransitionAsync(transition, cancellationToken).ConfigureAwait(false);
            switch (result.Disposition)
            {
                case TransitionDisposition.RevisionConflict:
                    continue;
                case TransitionDisposition.Committed:
                    notifications.Committed(result.Request!, result.Event!);
                    return new Applied(true, result.Request);
                default:
                    return new Applied(false, result.Request ?? current);
            }
        }
    }

    private readonly record struct Applied(bool Committed, StoredRequest? Request);
}
