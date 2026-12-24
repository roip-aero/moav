using Moav.Application.Requests.Abstractions;
using Moav.Contracts.Errors;
using Moav.Contracts.Requests;

namespace Moav.Application.Tests.Requests.Execution;

public sealed class RecoveryTests
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    private static async Task MoveAsync(ExecutionHarness harness, string id, RequestStatus status) =>
        await harness.Ledger.TransitionAsync(
            new RequestTransition(id, harness.Ledger[id].Detail.Revision, status, harness.Time.GetUtcNow()), Token);

    [Fact]
    public async Task Restart_resolves_uncertain_overdue_and_incompatible_work()
    {
        await using var harness = new ExecutionHarness();
        var running = await harness.SubmitAsync("a.extra-1");
        var cancelling = await harness.SubmitAsync("a.run-steps");
        var overdue = await harness.SubmitAsync("a.extra-2", timeoutMs: 1_000);
        var incompatible = await harness.SubmitAsync("a.extra-3");
        var resumable = await harness.SubmitAsync("a.acknowledge");
        await MoveAsync(harness, running, RequestStatus.Running);
        await MoveAsync(harness, cancelling, RequestStatus.Running);
        await MoveAsync(harness, cancelling, RequestStatus.CancellationRequested);
        harness.Time.Advance(TimeSpan.FromSeconds(2));

        var changed = ExecutionHarness.Compile(o => o.Id == "a.extra-3" ? o with { Description = "Changed." } : o);
        await using var restarted = harness.Create(changed);
        await restarted.RecoverAsync(Token);
        await restarted.RecoverAsync(Token);

        Assert.Equal(RequestStatus.Indeterminate, harness.Status(running));
        Assert.Equal(RequestStatus.Indeterminate, harness.Status(cancelling));
        Assert.Equal(ErrorCodes.OutcomeUnknown, harness.Ledger[running].Detail.Outcome!.Error!.Code);
        Assert.True(harness.Ledger[running].Detail.Outcome!.EffectUncertain);
        Assert.Equal(RequestStatus.TimedOut, harness.Status(overdue));
        Assert.Equal(RequestStatus.Failed, harness.Status(incompatible));
        Assert.Equal(ErrorCodes.IncompatibleOperation, harness.Ledger[incompatible].Detail.Outcome!.Error!.Code);
        Assert.Equal(RequestStatus.Accepted, harness.Status(resumable));
        Assert.Empty(harness.Provider.Calls);

        await restarted.DispatchAsync(Token);
        await harness.UntilCallsAsync(1);
        await restarted.DispatchAsync(Token);
        Assert.Equal(resumable, Assert.Single(harness.Provider.Calls).Invocation.RequestId);
        harness.Provider.For(resumable).Succeed("null");
        await harness.UntilStatusAsync(resumable, RequestStatus.Succeeded);
    }

    [Fact]
    public async Task An_interrupted_execution_is_never_executed_again()
    {
        await using var harness = new ExecutionHarness();
        var (id, _) = await harness.StartAsync();

        for (var restart = 0; restart < 2; restart++)
        {
            await using var restarted = harness.Create(harness.Catalog);
            await restarted.RecoverAsync(Token);
            await restarted.DispatchAsync(Token);
        }

        Assert.Equal(RequestStatus.Indeterminate, harness.Status(id));
        Assert.Single(harness.Provider.Calls);
    }

    [Fact]
    public async Task A_recovery_write_failure_surfaces_to_the_host()
    {
        await using var harness = new ExecutionHarness();
        var id = await harness.SubmitAsync();
        await MoveAsync(harness, id, RequestStatus.Running);
        harness.Ledger.FailTransition = _ => true;

        await Assert.ThrowsAsync<RequestLedgerUnavailableException>(() => harness.Dispatcher.StartAsync(Token));

        Assert.Empty(harness.Provider.Calls);
    }
}
