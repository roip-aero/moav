using Moav.Application.Catalog;
using Moav.Application.Requests.Abstractions;
using Moav.Application.Requests.Admission;
using Moav.Contracts.Errors;
using Moav.Contracts.Requests;
using Moav.Domain.Requests;
using Moav.Provider.Abstractions;

namespace Moav.Application.Requests.Execution;

/// <content>One occupied worker: from the Running commit until the handler exits.</content>
public sealed partial class RequestDispatcher
{
    // Three throttled writes fit in any second, which leaves room for the final one: at most four.
    private static readonly TimeSpan ProgressInterval = TimeSpan.FromMilliseconds(334);

    /// <summary>Takes a worker and a group slot, commits Running and only then calls the provider.</summary>
    private async Task<bool> TryStartAsync(StoredRequest request, OperationPlan plan, CancellationToken cancellationToken)
    {
        var requestId = request.Detail.RequestId;
        var key = request.Context.ConcurrencyKey;
        Execution execution;
        lock (sync)
        {
            if (stopping || executions.Count >= Options.Workers ||
                executions.Values.Count(e => e.Key == key) >= request.Context.ConcurrencyLimit)
            {
                return false;
            }

            execution = new Execution(this, request, DeadlineOf(request));
            executions.Add(requestId, execution);
        }

        var started = false;
        try
        {
            var result = await ledger.TransitionAsync(
                ExecutionOutcomes.Move(request, RequestStatus.Running, time.GetUtcNow()), cancellationToken).ConfigureAwait(false);
            if (result.Disposition != TransitionDisposition.Committed)
            {
                // Another writer changed the request; look again.
                Signal();
                return false;
            }

            notifications.Committed(result.Request!, result.Event!);
            execution.ArmDeadline();
            started = true;
            _ = Task.Run(() => ExecuteAsync(execution, result.Request!, plan), CancellationToken.None);
            return true;
        }
        finally
        {
            // No wake here: a failing ledger is retried after a delay, not in a loop.
            if (!started)
            {
                Release(execution);
            }
        }
    }

    private async Task ExecuteAsync(Execution execution, StoredRequest request, OperationPlan plan)
    {
        try
        {
            var invoked = false;
            HandlerOutcome outcome;
            if (stopping || execution.Cancellation.IsCancellationRequested || time.GetUtcNow() >= execution.Deadline)
            {
                outcome = new HandlerOutcome(HandlerEnd.Stopped);
            }
            else if (executor is IProviderHealth health && !RequestAdmissionService.AllowsExecution(plan,
                health.Current.Sources.Any(source => source.ProviderId == request.Detail.ProviderId &&
                    source.Connectivity is SourceConnectivity.Connected or SourceConnectivity.Degraded)))
            {
                outcome = new HandlerOutcome(HandlerEnd.Failed,
                    Error: new RequestError(ErrorCodes.ProviderUnavailable, "The provider is unavailable."));
            }
            else
            {
                invoked = true;
                try
                {
                    var detail = request.Detail;
                    var result = await executor!.ExecuteAsync(
                        new OperationInvocation(
                            detail.RequestId, detail.ProviderId, detail.OperationId, detail.OperationVersion, detail.EntityId, detail.Input),
                        execution,
                        execution.Cancellation.Token).ConfigureAwait(false);
                    outcome = ExecutionOutcomes.Evaluate(result, plan, Options.MaximumOutputBytes);
                }
                catch (OperationCanceledException) when (execution.Cancellation.IsCancellationRequested)
                {
                    outcome = new HandlerOutcome(HandlerEnd.Stopped);
                }
                catch (Exception exception)
                {
                    onFault?.Invoke(exception);
                    outcome = ExecutionOutcomes.Threw();
                }
            }

            await CompleteAsync(execution, outcome, invoked).ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            onFault?.Invoke(exception);
        }
        finally
        {
            Release(execution);
            Signal();
        }
    }

    private async Task CompleteAsync(Execution execution, HandlerOutcome outcome, bool invoked)
    {
        var observedAt = time.GetUtcNow();
        var expired = observedAt >= execution.Deadline;
        execution.DisarmDeadline();
        execution.CloseProgress();
        var requestId = execution.RequestId;
        var interrupted = stopping;
        RequestTransition? Decide(StoredRequest current)
        {
            var at = RevisionTime(current);
            return current.Detail.Status switch
            {
                RequestStatus.Accepted => null,
                _ when expired => ExecutionOutcomes.TimedOut(current, at),
                _ when outcome.End == HandlerEnd.Succeeded => ExecutionOutcomes.Succeeded(current, at, outcome.Result!.Value),
                _ when outcome.End == HandlerEnd.Failed =>
                    ExecutionOutcomes.Fail(current, at, outcome.Error!, outcome.EffectUncertain),
                RequestStatus.CancellationRequested => ExecutionOutcomes.Move(current, RequestStatus.Cancelled, at),
                _ when interrupted => ExecutionOutcomes.Indeterminate(current, at),
                // Stopped without anyone asking it to.
                _ => ExecutionOutcomes.Fail(current, at, ExecutionOutcomes.Threw().Error!, uncertain: true),
            };
        }

        try
        {
            await PersistAsync().ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            onFault?.Invoke(exception);
            unwritten[requestId] = PersistAsync;
        }

        async Task PersistAsync()
        {
            var applied = await FinishAsync(execution, Decide).ConfigureAwait(false);
            var late = applied.Request is { } request && RequestLifecycle.IsTerminal(request.Detail.Status) &&
                (!applied.Committed || expired);
            if (late && invoked)
            {
                var code = outcome.End switch
                {
                    HandlerEnd.Succeeded => "LATE_SUCCESS",
                    HandlerEnd.Failed => "LATE_FAILURE",
                    _ => "LATE_CANCELLATION",
                };
                await RecordEvidenceAsync(new LateEvidence(
                    requestId, observedAt, code, "The handler exited after the request was terminal.")).ConfigureAwait(false);
            }
        }
    }

    private async Task RecordEvidenceAsync(LateEvidence evidence)
    {
        Task WriteAsync() => ledger.RecordLateEvidenceAsync(evidence, CancellationToken.None);

        try
        {
            await WriteAsync().ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            // The transition is already durable. Retry only this evidence, without retaining the handler or result.
            unwritten[evidence.RequestId] = WriteAsync;
            onFault?.Invoke(exception);
            Signal();
        }
    }

    private async Task ExpireAsync(Execution execution)
    {
        try
        {
            _ = CancelHandlerAsync(execution);
            await FinishAsync(execution, Expire).ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            onFault?.Invoke(exception);
            // An outcome observed by the handler takes precedence over this entry.
            unwritten.TryAdd(execution.RequestId, () => FinishAsync(execution, Expire));
            Signal();
        }

        RequestTransition? Expire(StoredRequest current) =>
            current.Detail.Status == RequestStatus.Accepted ? null : ExecutionOutcomes.TimedOut(current, RevisionTime(current));
    }

    private async Task<Applied> FinishAsync(Execution execution, Func<StoredRequest, RequestTransition?> decide)
    {
        await execution.Writes.WaitAsync(CancellationToken.None).ConfigureAwait(false);
        try
        {
            return await ApplyAsync(execution.RequestId, decide, CancellationToken.None, execution).ConfigureAwait(false);
        }
        finally
        {
            execution.Writes.Release();
        }
    }

    private async Task WriteProgressAsync(string requestId, RequestProgress progress)
    {
        while (true)
        {
            var current = await ledger.GetAsync(requestId, CancellationToken.None).ConfigureAwait(false);
            if (current is null || !RequestLifecycle.AcceptsProgress(current.Detail.Status))
            {
                return;
            }

            var result = await ledger.RecordProgressAsync(
                new RequestProgressUpdate(requestId, current.Detail.Revision, progress, RevisionTime(current)), CancellationToken.None)
                .ConfigureAwait(false);
            if (result.Disposition == TransitionDisposition.RevisionConflict)
            {
                continue;
            }

            if (result.Disposition == TransitionDisposition.Committed)
            {
                notifications.Committed(result.Request!, result.Event!);
            }

            return;
        }
    }

    private void Release(Execution execution)
    {
        execution.Stop();
        lock (sync)
        {
            executions.Remove(execution.RequestId);
        }

        execution.Exited.TrySetResult();
    }

    /// <summary>In-memory state of one occupied worker, and the progress sink given to its handler.</summary>
    private sealed class Execution : IProgress<RequestProgress>
    {
        private readonly RequestDispatcher owner;
        private readonly bool supportsProgress;
        private readonly Lock progressSync = new();
        private readonly ITimer deadlineTimer;
        private readonly ITimer progressTimer;
        private RequestProgress? latest;
        private DateTimeOffset? lastProgress;
        private bool progressScheduled;
        private bool progressClosed;

        public Execution(RequestDispatcher owner, StoredRequest request, DateTimeOffset deadline)
        {
            this.owner = owner;
            supportsProgress = request.Context.SupportsProgress;
            RequestId = request.Detail.RequestId;
            Key = request.Context.ConcurrencyKey;
            Deadline = deadline;
            deadlineTimer = owner.time.CreateTimer(_ => OnDeadline(), null, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
            progressTimer = owner.time.CreateTimer(_ => OnProgressDue(), null, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
        }

        public string RequestId { get; }

        public string Key { get; }

        public DateTimeOffset Deadline { get; }

        /// <summary>Serializes this process's writes so revisions are published in order.</summary>
        public SemaphoreSlim Writes { get; } = new(1, 1);

        public CancellationTokenSource Cancellation { get; } = new();

        public TaskCompletionSource Exited { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public void DisarmDeadline() => deadlineTimer.Dispose();

        public void ArmDeadline()
        {
            var remaining = Deadline - owner.time.GetUtcNow();
            deadlineTimer.Change(remaining > TimeSpan.Zero ? remaining : TimeSpan.Zero, Timeout.InfiniteTimeSpan);
        }

        /// <summary>Never blocks: keeps the latest value and writes it when the throttle allows.</summary>
        public void Report(RequestProgress value)
        {
            if (!supportsProgress || value is null)
            {
                return;
            }

            lock (progressSync)
            {
                if (!progressClosed)
                {
                    latest = ExecutionOutcomes.Bound(value);
                    ScheduleProgress();
                }
            }
        }

        /// <summary>Ends progress and returns the value that has not been written yet.</summary>
        public RequestProgress? CloseProgress()
        {
            lock (progressSync)
            {
                progressClosed = true;
                progressTimer.Dispose();
                return latest;
            }
        }

        public void ConfirmProgress(RequestProgress value)
        {
            lock (progressSync)
            {
                if (ReferenceEquals(latest, value))
                {
                    latest = null;
                }
            }
        }

        public void Stop()
        {
            deadlineTimer.Dispose();
            progressTimer.Dispose();
        }

        private void OnDeadline()
        {
            // A system timer may fire slightly before the wall clock reaches the deadline.
            if (owner.time.GetUtcNow() < Deadline)
            {
                ArmDeadline();
                return;
            }

            _ = owner.ExpireAsync(this);
        }

        // Callers hold progressSync.
        private void ScheduleProgress()
        {
            if (progressScheduled || latest is null)
            {
                return;
            }

            progressScheduled = true;
            var wait = lastProgress is { } last ? last + ProgressInterval - owner.time.GetUtcNow() : TimeSpan.Zero;
            if (wait > TimeSpan.Zero)
            {
                progressTimer.Change(wait, Timeout.InfiniteTimeSpan);
            }
            else
            {
                _ = Task.Run(FlushProgressAsync);
            }
        }

        // Checks the interval again, because a system timer may fire early.
        private void OnProgressDue()
        {
            lock (progressSync)
            {
                if (!progressClosed)
                {
                    progressScheduled = false;
                    ScheduleProgress();
                }
            }
        }

        private async Task FlushProgressAsync()
        {
            await Writes.WaitAsync().ConfigureAwait(false);
            try
            {
                RequestProgress value;
                lock (progressSync)
                {
                    if (progressClosed || latest is null)
                    {
                        return;
                    }

                    value = latest;
                    lastProgress = owner.time.GetUtcNow();
                }

                await owner.WriteProgressAsync(RequestId, value).ConfigureAwait(false);
                ConfirmProgress(value);
            }
            catch (Exception exception)
            {
                owner.onFault?.Invoke(exception);
            }
            finally
            {
                Writes.Release();
                lock (progressSync)
                {
                    progressScheduled = false;
                    if (!progressClosed)
                    {
                        ScheduleProgress();
                    }
                }
            }
        }
    }
}
