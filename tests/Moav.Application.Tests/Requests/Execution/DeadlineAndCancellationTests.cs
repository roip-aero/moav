using Moav.Application.Requests.Execution;
using Moav.Contracts.Errors;
using Moav.Contracts.Requests;
using Moav.Provider.Abstractions;

namespace Moav.Application.Tests.Requests.Execution;

public sealed class DeadlineAndCancellationTests
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Expired_queued_work_never_executes()
    {
        await using var harness = new ExecutionHarness();
        var (_, call) = await harness.StartAsync();
        var queued = await harness.SubmitAsync(timeoutMs: 1_000);

        harness.Time.Advance(TimeSpan.FromSeconds(1));
        await harness.DispatchAsync();

        Assert.Equal(RequestStatus.TimedOut, harness.Status(queued));
        Assert.False(harness.Ledger[queued].Detail.Outcome!.EffectUncertain);
        call.Succeed("null");
        await harness.UntilIdleAsync();
        await harness.DispatchAsync();
        Assert.Single(harness.Provider.Calls);
    }

    [Fact]
    public async Task The_started_dispatcher_expires_queued_work_on_its_own()
    {
        await using var harness = new ExecutionHarness();
        await harness.Dispatcher.StartAsync(Token);
        await harness.SubmitAsync();
        var queued = await harness.SubmitAsync(timeoutMs: 1_000);
        harness.Dispatcher.Signal();
        await harness.UntilCallsAsync(1);

        await ExecutionHarness.UntilAsync(() =>
        {
            harness.Time.Advance(TimeSpan.FromMilliseconds(100));
            return harness.Status(queued) == RequestStatus.TimedOut;
        });
    }

    [Fact]
    public async Task A_timed_out_handler_that_ignores_cancellation_keeps_its_slots()
    {
        await using var harness = new ExecutionHarness(new RequestExecutionOptions { Workers = 1 });
        var (id, call) = await harness.StartAsync(timeoutMs: 1_000);
        var sameGroup = await harness.SubmitAsync();
        var otherGroup = await harness.SubmitAsync("a.extra-1");

        harness.Time.Advance(TimeSpan.FromMilliseconds(999));
        Assert.Equal(RequestStatus.Running, harness.Status(id));
        harness.Time.Advance(TimeSpan.FromMilliseconds(1));
        await harness.UntilStatusAsync(id, RequestStatus.TimedOut);
        await ExecutionHarness.UntilAsync(() => call.Token.IsCancellationRequested);
        await harness.DispatchAsync();

        var terminal = harness.Ledger[id].Detail;
        Assert.Equal(ErrorCodes.DeadlineExceeded, terminal.Outcome!.Error!.Code);
        Assert.True(terminal.Outcome.EffectUncertain);
        Assert.Equal(1, harness.Dispatcher.ActiveExecutions);
        Assert.Equal(RequestStatus.Accepted, harness.Status(sameGroup));
        Assert.Equal(RequestStatus.Accepted, harness.Status(otherGroup));

        call.Succeed("null");
        await harness.UntilIdleAsync();
        Assert.Equal(terminal, harness.Ledger[id].Detail);
        Assert.Equal("LATE_SUCCESS", Assert.Single(harness.Ledger.Evidence).Code);
        await harness.DispatchAsync();
        await harness.UntilCallsAsync(2);
    }

    [Fact]
    public async Task A_result_observed_at_the_deadline_does_not_beat_it()
    {
        await using var harness = new ExecutionHarness();
        var (id, call) = await harness.StartAsync(timeoutMs: 1_000);
        // Fail the timer's own write so only the result can decide.
        harness.Ledger.FailTransition = t => t.Status == RequestStatus.TimedOut;
        harness.Time.Advance(TimeSpan.FromSeconds(1));
        harness.Ledger.FailTransition = null;

        call.Succeed("null");
        await harness.UntilIdleAsync();
        await harness.DispatchAsync();

        Assert.Equal(RequestStatus.TimedOut, harness.Status(id));
        Assert.Null(harness.Ledger[id].Detail.Outcome!.Result);
    }

    [Fact]
    public async Task Queued_cancellation_is_immediate_and_repeatable()
    {
        await using var harness = new ExecutionHarness();
        var id = await harness.SubmitAsync();

        var first = await harness.Dispatcher.CancelAsync(id, Token);
        var again = await harness.Dispatcher.CancelAsync(id, Token);
        await harness.DispatchAsync();

        Assert.Equal(CancellationDisposition.Accepted, first.Disposition);
        Assert.Equal(RequestStatus.Cancelled, first.Request!.Detail.Status);
        Assert.Equal(CancellationDisposition.Unchanged, again.Disposition);
        Assert.Equal(first.Request.Detail.Revision, again.Request!.Detail.Revision);
        Assert.Empty(harness.Provider.Calls);
        Assert.Equal(CancellationDisposition.NotFound, (await harness.Dispatcher.CancelAsync("absent", Token)).Disposition);
    }

    [Theory]
    [InlineData("a.run-steps", CancellationDisposition.Accepted, RequestStatus.CancellationRequested)]
    [InlineData("a.acknowledge", CancellationDisposition.NotCancellable, RequestStatus.Running)]
    public async Task Queued_cancellation_that_loses_to_dispatch_is_decided_again(
        string operation, CancellationDisposition expected, RequestStatus status)
    {
        await using var harness = new ExecutionHarness();
        var id = await harness.SubmitAsync(operation);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        harness.Ledger.BeforeTransition = async transition =>
        {
            if (transition.Status == RequestStatus.Cancelled)
            {
                entered.TrySetResult();
                await release.Task;
            }
        };

        // Without a cancellable operation the only write of the call is the one that loses.
        var cancel = harness.Dispatcher.CancelAsync(id, Token);
        await entered.Task;
        await harness.DispatchAsync();
        await harness.UntilCallsAsync(1);
        release.SetResult();
        var result = await cancel;

        Assert.Equal(expected, result.Disposition);
        Assert.Equal(status, harness.Status(id));
        if (expected == CancellationDisposition.Accepted)
        {
            await ExecutionHarness.UntilAsync(() => harness.Provider.For(id).Token.IsCancellationRequested);
        }
    }

    [Fact]
    public async Task Running_cancellation_waits_for_confirmation()
    {
        await using var harness = new ExecutionHarness();
        var (id, call) = await harness.StartAsync("a.run-steps");

        var first = await harness.Dispatcher.CancelAsync(id, Token);
        var again = await harness.Dispatcher.CancelAsync(id, Token);
        await ExecutionHarness.UntilAsync(() => call.Token.IsCancellationRequested);

        Assert.Equal(RequestStatus.CancellationRequested, first.Request!.Detail.Status);
        Assert.Equal(CancellationDisposition.Unchanged, again.Disposition);
        Assert.Equal(first.Request.Detail.Revision, again.Request!.Detail.Revision);

        call.Completion.SetCanceled(call.Token);
        await harness.UntilStatusAsync(id, RequestStatus.Cancelled);
        await harness.UntilIdleAsync();
    }

    [Fact]
    public async Task Noncancellable_running_work_conflicts()
    {
        await using var harness = new ExecutionHarness();
        var (id, call) = await harness.StartAsync();

        var result = await harness.Dispatcher.CancelAsync(id, Token);

        Assert.Equal(CancellationDisposition.NotCancellable, result.Disposition);
        Assert.Equal(RequestStatus.Running, harness.Status(id));
        Assert.False(call.Token.IsCancellationRequested);
    }

    public enum Competitor
    {
        Success,
        Failure,
        Timeout,
    }

    [Theory]
    [InlineData(Competitor.Success, RequestStatus.Succeeded, true)]
    [InlineData(Competitor.Success, RequestStatus.Succeeded, false)]
    [InlineData(Competitor.Failure, RequestStatus.Failed, true)]
    [InlineData(Competitor.Failure, RequestStatus.Failed, false)]
    [InlineData(Competitor.Timeout, RequestStatus.TimedOut, true)]
    [InlineData(Competitor.Timeout, RequestStatus.TimedOut, false)]
    public async Task Cancellation_races_produce_one_terminal_revision(Competitor competitor, RequestStatus expected, bool cancelFirst)
    {
        await using var harness = new ExecutionHarness();
        var (id, call) = await harness.StartAsync("a.run-steps", timeoutMs: 1_000);
        var held = cancelFirst
            ? RequestStatus.CancellationRequested
            : expected;
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        harness.Ledger.BeforeTransition = async transition =>
        {
            if (transition.Status == held && entered.TrySetResult())
            {
                await release.Task;
            }
        };

        void Compete()
        {
            switch (competitor)
            {
                case Competitor.Success:
                    call.Succeed("""{"completedSteps":2}""");
                    break;
                case Competitor.Failure:
                    call.Completion.SetResult(OperationResult.Failure(ErrorCodes.ProviderFailure, "synthetic"));
                    break;
                default:
                    harness.Time.Advance(TimeSpan.FromSeconds(1));
                    break;
            }
        }

        // The first writer is held at the ledger while the second arrives.
        Task<CancellationOutcome> cancel;
        if (cancelFirst)
        {
            cancel = harness.Dispatcher.CancelAsync(id, Token);
            await entered.Task;
            Compete();
        }
        else
        {
            Compete();
            await entered.Task;
            cancel = harness.Dispatcher.CancelAsync(id, Token);
        }

        release.SetResult();
        await cancel;
        if (competitor == Competitor.Timeout)
        {
            call.Completion.TrySetResult(OperationResult.Failure(ErrorCodes.ProviderFailure, "late"));
        }

        await harness.UntilIdleAsync();
        await harness.UntilStatusAsync(id, expected);

        var events = harness.Ledger.Events(id);
        Assert.Single(events, e => e.Status is RequestStatus.Succeeded or RequestStatus.Failed or RequestStatus.TimedOut
            or RequestStatus.Cancelled or RequestStatus.Indeterminate);
        Assert.Equal(expected, events[^1].Status);
        Assert.Equal(Enumerable.Range(1, events.Count).Select(i => (long)i), events.Select(e => e.Revision));
    }

    [Fact]
    public async Task A_terminal_write_that_fails_is_retried_with_the_observed_outcome()
    {
        await using var harness = new ExecutionHarness();
        var (id, call) = await harness.StartAsync(timeoutMs: 1_000);
        harness.Ledger.FailTransition = t => t.Status == RequestStatus.Succeeded;
        call.Succeed("null");
        await harness.UntilIdleAsync();
        Assert.Equal(RequestStatus.Running, harness.Status(id));

        harness.Ledger.FailTransition = null;
        harness.Time.Advance(TimeSpan.FromSeconds(2));
        await harness.DispatchAsync();

        Assert.Equal(RequestStatus.Succeeded, harness.Status(id));
    }

    [Fact]
    public async Task Stopping_cancels_executions_and_leaves_unconfirmed_outcomes_indeterminate()
    {
        await using var harness = new ExecutionHarness();
        harness.Provider.Cooperative = true;
        var (id, _) = await harness.StartAsync();
        var queued = await harness.SubmitAsync();

        await harness.Dispatcher.StopAsync(Token);
        await harness.DispatchAsync();

        Assert.Equal(RequestStatus.Indeterminate, harness.Status(id));
        Assert.Equal(RequestStatus.Accepted, harness.Status(queued));
        Assert.Single(harness.Provider.Calls);
    }
}
