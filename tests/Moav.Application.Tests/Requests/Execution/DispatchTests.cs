using Moav.Application.Requests.Abstractions;
using Moav.Application.Requests.Execution;
using Moav.Contracts.Requests;

namespace Moav.Application.Tests.Requests.Execution;

public sealed class DispatchTests
{
    [Fact]
    public void Defaults_are_four_workers_one_hundred_pending_and_bounded_time()
    {
        var options = new RequestExecutionOptions();

        Assert.Equal(4, options.Workers);
        Assert.Equal(100, options.MaximumPending);
        Assert.Equal(1024 * 1024, options.MaximumOutputBytes);
        Assert.Equal(TimeSpan.FromSeconds(30), RequestDeadlines.Default);
        Assert.Equal(TimeSpan.FromSeconds(120), RequestDeadlines.Maximum);

        var now = DateTimeOffset.UnixEpoch;
        Assert.Equal(now.AddSeconds(30), RequestDeadlines.Resolve(now, new(100, 30_000, 120_000), null));
        Assert.Equal(now.AddSeconds(120), RequestDeadlines.Resolve(now, new(100, 30_000, 120_000), 120_000));
        Assert.Throws<ArgumentOutOfRangeException>(() => RequestDeadlines.Resolve(now, new(100, 30_000, 120_000), 120_001));
        Assert.Throws<ArgumentOutOfRangeException>(() => RequestDeadlines.Resolve(now, new(100, 30_000, 120_000), 99));
    }

    [Fact]
    public async Task Running_is_committed_before_the_first_provider_call()
    {
        await using var harness = new ExecutionHarness();
        var seen = new List<RequestStatus>();
        harness.Provider.OnCall = invocation => seen.Add(harness.Status(invocation.RequestId));

        var (id, call) = await harness.StartAsync();

        Assert.Equal([RequestStatus.Running], seen);
        call.Succeed("null");
        await harness.UntilStatusAsync(id, RequestStatus.Succeeded);
        Assert.Equal(["Accepted", "Running", "Succeeded"], harness.Ledger.Events(id).Select(e => e.Status.ToString()));
        Assert.Equal([2L, 3L], harness.Ledger.Published.Select(e => e.Revision));
    }

    [Fact]
    public async Task A_failed_running_write_makes_no_provider_call()
    {
        await using var harness = new ExecutionHarness();
        harness.Ledger.FailTransition = t => t.Status == RequestStatus.Running;
        var id = await harness.SubmitAsync();

        await harness.DispatchAsync();
        await harness.DispatchAsync();

        Assert.Empty(harness.Provider.Calls);
        Assert.Empty(harness.Ledger.Published);
        Assert.Equal(RequestStatus.Accepted, harness.Status(id));
        Assert.Equal(0, harness.Dispatcher.ActiveExecutions);

        harness.Ledger.FailTransition = null;
        await harness.DispatchAsync();
        await harness.UntilCallsAsync(1);
    }

    [Theory]
    [InlineData(RequestStatus.Running, null)]
    [InlineData(RequestStatus.TimedOut, 1_000)]
    public async Task A_failing_ledger_is_retried_after_a_delay_not_in_a_loop(RequestStatus failing, int? timeoutMs)
    {
        await using var harness = new ExecutionHarness();
        var attempts = 0;
        harness.Ledger.FailTransition = t =>
        {
            if (t.Status != failing)
            {
                return false;
            }

            Interlocked.Increment(ref attempts);
            return true;
        };
        await harness.Dispatcher.StartAsync(TestContext.Current.CancellationToken);
        await harness.SubmitAsync(timeoutMs: timeoutMs);
        if (timeoutMs is not null)
        {
            harness.Time.Advance(TimeSpan.FromSeconds(2));
        }

        harness.Dispatcher.Signal();
        await ExecutionHarness.UntilAsync(() => Volatile.Read(ref attempts) > 0);
        await Task.Delay(200, TestContext.Current.CancellationToken);

        Assert.InRange(Volatile.Read(ref attempts), 1, 2);
        Assert.Empty(harness.Provider.Calls);
    }

    [Fact]
    public async Task The_started_dispatcher_picks_up_signalled_work()
    {
        await using var harness = new ExecutionHarness();
        await harness.Dispatcher.StartAsync(TestContext.Current.CancellationToken);
        var id = await harness.SubmitAsync();

        harness.Dispatcher.Signal();

        await harness.UntilCallsAsync(1);
        harness.Provider.For(id).Succeed("null");
        await harness.UntilStatusAsync(id, RequestStatus.Succeeded);
    }

    [Fact]
    public async Task One_execution_per_operation_runs_in_fifo_order()
    {
        await using var harness = new ExecutionHarness();
        var first = await harness.SubmitAsync();
        var second = await harness.SubmitAsync();
        var third = await harness.SubmitAsync();

        await harness.DispatchAsync();
        await harness.UntilCallsAsync(1);
        await harness.DispatchAsync();

        Assert.Equal(RequestStatus.Accepted, harness.Status(second));
        harness.Provider.For(first).Succeed("null");
        await harness.UntilIdleAsync();
        await harness.DispatchAsync();
        await harness.UntilCallsAsync(2);
        Assert.Equal(second, harness.Provider.Calls[1].Invocation.RequestId);
        Assert.Equal(RequestStatus.Accepted, harness.Status(third));
    }

    [Fact]
    public async Task A_shared_group_blocks_its_members_while_an_independent_group_progresses()
    {
        await using var harness = new ExecutionHarness();
        var (steps, call) = await harness.StartAsync("a.run-steps");
        var sameGroup = await harness.SubmitAsync("a.fail");
        var independent = await harness.SubmitAsync("a.acknowledge");

        await harness.DispatchAsync();
        await harness.UntilCallsAsync(2);

        Assert.Equal(RequestStatus.Accepted, harness.Status(sameGroup));
        Assert.Equal(RequestStatus.Running, harness.Status(independent));
        call.Succeed("""{"completedSteps":2}""");
        await harness.UntilStatusAsync(steps, RequestStatus.Succeeded);
        await ExecutionHarness.UntilAsync(() => harness.Dispatcher.ActiveExecutions == 1);
        await harness.DispatchAsync();
        Assert.Equal(RequestStatus.Running, harness.Status(sameGroup));
    }

    [Fact]
    public async Task At_most_four_workers_execute_at_once()
    {
        await using var harness = new ExecutionHarness();
        var ids = new List<string>();
        foreach (var operation in new[] { "a.extra-1", "a.extra-2", "a.extra-3", "a.extra-4", "a.acknowledge" })
        {
            ids.Add(await harness.SubmitAsync(operation));
        }

        await harness.DispatchAsync();
        await harness.UntilCallsAsync(4);
        await harness.DispatchAsync();

        Assert.Equal(RequestStatus.Accepted, harness.Status(ids[4]));
        harness.Provider.For(ids[2]).Succeed("null");
        await ExecutionHarness.UntilAsync(() => harness.Dispatcher.ActiveExecutions == 3);
        await harness.DispatchAsync();
        await harness.UntilCallsAsync(5);
    }

    [Fact]
    public async Task The_pending_limit_bounds_queued_work()
    {
        await using var harness = new ExecutionHarness();
        for (var i = 0; i < 100; i++)
        {
            await harness.SubmitAsync();
        }

        var template = harness.Ledger["request-1"];
        var rejected = await harness.Ledger.AdmitAsync(
            new NewRequest("request-101", new SubmitRequest(ExecutionHarness.Source, "a.acknowledge", 1, "key-101", template.Detail.Input),
                "f", template.Context, template.Detail.AcceptedAt, template.Detail.Deadline),
            harness.Dispatcher.Options.MaximumPending,
            TestContext.Current.CancellationToken);

        Assert.Equal(AdmissionDisposition.CapacityExhausted, rejected.Disposition);
    }
}
