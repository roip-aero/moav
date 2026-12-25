using Moav.Contracts.Requests;
using Moav.Provider.Abstractions;

namespace Moav.Application.Tests.Requests.Execution;

public sealed class GateTests
{
    [Fact]
    public async Task Accepted_operation_fails_without_invocation_when_origin_disconnects()
    {
        await using var h = new ExecutionHarness();
        var id = await h.SubmitAsync();
        h.Provider.Interrupt();
        await h.DispatchAsync();
        await ExecutionHarness.UntilAsync(() => h.Provider.Calls.Count != 0 || h.Status(id) == RequestStatus.Failed);
        Assert.Empty(h.Provider.Calls);
        Assert.Equal(Moav.Contracts.Errors.ErrorCodes.ProviderUnavailable, h.Ledger[id].Detail.Outcome!.Error?.Code);
    }

    [Fact]
    public async Task Blocked_deadline_crossed_during_scheduling_still_wakes_dispatch()
    {
        await using var h = new ExecutionHarness();
        await h.StartAsync();
        var queued = await h.SubmitAsync(timeoutMs: 1000);

        // Recovery sees 0 ms, eligibility sees 500 ms, the next clock read reaches the deadline.
        h.Time.AutoAdvanceAmount = TimeSpan.FromMilliseconds(500);
        await h.Dispatcher.StartAsync(TestContext.Current.CancellationToken);
        await ExecutionHarness.UntilAsync(() =>
        {
            h.Time.Advance(TimeSpan.FromMilliseconds(1));
            return h.Status(queued) == RequestStatus.TimedOut;
        });
        Assert.Single(h.Provider.Calls);
    }

    [Theory]
    [InlineData("LATE_SUCCESS")]
    [InlineData("LATE_FAILURE")]
    [InlineData("LATE_CANCELLATION")]
    public async Task Late_evidence_survives_repeated_write_failures(string code)
    {
        await using var h = new ExecutionHarness();
        var (id, call) = await h.StartAsync(timeoutMs: 1000);
        h.Time.Advance(TimeSpan.FromSeconds(1));
        await h.UntilStatusAsync(id, RequestStatus.TimedOut);
        h.Ledger.FailEvidence = true;
        if (code == "LATE_SUCCESS")
        {
            call.Succeed("null");
        }
        else if (code == "LATE_FAILURE")
        {
            call.Completion.SetResult(OperationResult.Failure("FAILED", "Synthetic failure"));
        }
        else
        {
            call.Completion.SetCanceled(call.Token);
        }

        await h.UntilIdleAsync();
        await h.DispatchAsync();
        h.Ledger.FailEvidence = false;
        h.Time.Advance(TimeSpan.FromSeconds(1));
        await h.DispatchAsync();
        await h.DispatchAsync();

        var evidence = Assert.Single(h.Ledger.Evidence);
        Assert.Equal(code, evidence.Code);
        Assert.Equal(h.Ledger[id].Detail.Deadline, evidence.ObservedAt);
        Assert.Equal(RequestStatus.TimedOut, h.Status(id));
    }

    [Theory]
    [InlineData("cancel")]
    [InlineData("shutdown")]
    [InlineData("deadline")]
    public async Task Throwing_cancellation_callbacks_are_reported(string trigger)
    {
        var fault = new TaskCompletionSource<Exception>(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var h = new ExecutionHarness(onFault: error => fault.TrySetResult(error));
        var (id, call) = await h.StartAsync("a.run-steps", timeoutMs: 1000);
        var failure = new InvalidOperationException("Synthetic callback failure");
        using var registration = call.Token.Register(() => throw failure);
        if (trigger == "cancel")
        {
            await h.Dispatcher.CancelAsync(id, TestContext.Current.CancellationToken);
            Assert.Equal(RequestStatus.CancellationRequested, h.Status(id));
        }
        else if (trigger == "shutdown")
        {
            await h.Dispatcher.StopAsync(new CancellationToken(canceled: true));
        }
        else
        {
            h.Time.Advance(TimeSpan.FromSeconds(1));
            await h.UntilStatusAsync(id, RequestStatus.TimedOut);
        }

        call.Completion.SetCanceled(call.Token);
        await h.UntilIdleAsync();
        var reported = await fault.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
        Assert.Same(failure, reported.GetBaseException());
    }

    [Fact]
    public async Task Timeout_keeps_latest_throttled_progress()
    {
        await using var h = new ExecutionHarness();
        var (id, call) = await h.StartAsync("a.run-steps", timeoutMs: 1000);
        h.Time.Advance(TimeSpan.FromMilliseconds(900));
        call.Progress.Report(new RequestProgress(50));
        await ExecutionHarness.UntilAsync(() => h.Ledger[id].Detail.Progress?.Percent == 50);
        call.Progress.Report(new RequestProgress(90));
        h.Time.Advance(TimeSpan.FromMilliseconds(100));
        await h.UntilStatusAsync(id, RequestStatus.TimedOut);
        Assert.Equal(90, h.Ledger[id].Detail.Progress?.Percent);
        Assert.Equal(2, h.Ledger.Events(id).Count(e => e.Progress is not null));
    }

    [Fact]
    public async Task Failed_progress_write_is_retried_without_another_report()
    {
        var failed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var h = new ExecutionHarness(onFault: _ => failed.TrySetResult());
        var (id, call) = await h.StartAsync("a.run-steps");
        h.Ledger.FailProgress = true;
        call.Progress.Report(new RequestProgress(75));
        await failed.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
        h.Ledger.FailProgress = false;
        call.Succeed("""{"completedSteps":2}""");
        await h.UntilIdleAsync();
        Assert.Equal(75, h.Ledger[id].Detail.Progress?.Percent);
        Assert.Equal(RequestStatus.Succeeded, h.Status(id));
    }

    [Fact]
    public async Task Terminal_timestamp_follows_final_progress_even_when_clock_advances_during_completion()
    {
        await using var h = new ExecutionHarness();
        var (id, call) = await h.StartAsync("a.run-steps");
        call.Progress.Report(new RequestProgress(50));
        await ExecutionHarness.UntilAsync(() => h.Ledger[id].Detail.Progress?.Percent == 50);
        call.Progress.Report(new RequestProgress(90));
        h.Time.AutoAdvanceAmount = TimeSpan.FromMilliseconds(1);
        call.Succeed("""{"completedSteps":2}""");
        await h.UntilIdleAsync();

        var events = h.Ledger.Events(id);
        Assert.Equal(90, events[^2].Progress?.Percent);
        Assert.Equal(RequestStatus.Succeeded, events[^1].Status);
        Assert.True(events[^1].Timestamp >= events[^2].Timestamp);
        Assert.Equal(events[^1].Timestamp, h.Ledger[id].Detail.UpdatedAt);
    }

    [Fact]
    public async Task Closing_dispatch_keeps_queued_work_accepted_even_after_a_slot_opens_before_drain()
    {
        await using var h = new ExecutionHarness();
        var (_, call) = await h.StartAsync();
        var queued = await h.SubmitAsync();
        h.Dispatcher.BeginShutdown();
        call.Succeed("null");
        await h.UntilIdleAsync();
        await h.DispatchAsync();

        Assert.Equal(RequestStatus.Accepted, h.Status(queued));
        Assert.Single(h.Provider.Calls);
    }

    [Fact]
    public async Task Final_progress_failure_retries_before_timeout_even_if_handler_exits()
    {
        await using var h = new ExecutionHarness();
        var (id, call) = await h.StartAsync("a.run-steps", timeoutMs: 1000);
        h.Ledger.FailProgress = true;
        call.Progress.Report(new RequestProgress(80));
        h.Time.Advance(TimeSpan.FromSeconds(1));
        call.Succeed("""{"completedSteps":2}""");
        await h.UntilIdleAsync();

        h.Ledger.FailProgress = false;
        await h.DispatchAsync();
        Assert.Equal(RequestStatus.TimedOut, h.Status(id));
        Assert.Equal(80, h.Ledger[id].Detail.Progress?.Percent);
        Assert.Equal("LATE_SUCCESS", Assert.Single(h.Ledger.Evidence).Code);
        Assert.Single(h.Ledger.Events(id), e => e.Progress is not null);
    }
}
