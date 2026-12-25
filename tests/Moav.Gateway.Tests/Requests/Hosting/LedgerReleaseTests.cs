using Microsoft.Extensions.DependencyInjection;
using Moav.Application.Requests.Abstractions;
using Moav.Gateway.Runtime;
using static Moav.Gateway.Tests.Requests.Hosting.RequestHostFactory;

namespace Moav.Gateway.Tests.Requests.Hosting;

public sealed class LedgerReleaseTests
{
    [Fact]
    public async Task HostDisposalWaitsForRunningLedgerCallsAndLeavesTheDirectoryDeletable()
    {
        var token = TestContext.Current.CancellationToken;
        using var directory = new LedgerDirectory();
        await using var host = Create(directory);
        using var client = await host.StartAsync();
        var id = await SubmitAsync(client, Submission("synthetic"));
        await UntilStatusAsync(client, id, "succeeded");

        // Holds one call of this test inside the ledger, as a slow disk would hold a call still running at shutdown.
        var ledger = host.Services.GetRequiredService<GatewayLedger>();
        var held = new AsyncLocal<bool>();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        ledger.BeforeCallForTests = () =>
        {
            if (!held.Value)
            {
                return Task.CompletedTask;
            }

            entered.TrySetResult();
            return release.Task;
        };
        var running = Task.Run(
            () =>
            {
                held.Value = true;
                return ledger.GetAsync(id, token);
            },
            token);
        await entered.Task.WaitAsync(ProviderGatewayFactory.HangGuard, token);

        var disposal = host.DisposeAsync().AsTask();
        try
        {
            // Never completes while the call is held; without the wait it completes within milliseconds.
            var first = await Task.WhenAny(disposal, Task.Delay(TimeSpan.FromSeconds(1), token));
            Assert.NotSame(disposal, first);
        }
        finally
        {
            release.SetResult();
        }

        await disposal.WaitAsync(ProviderGatewayFactory.HangGuard, token);
        Assert.Equal(id, (await running)!.Detail.RequestId);
        directory.DeleteNow();

        // A straggler is refused instead of reopening the file.
        await Assert.ThrowsAsync<RequestLedgerUnavailableException>(() => ledger.GetAsync(id, token));
        Assert.False(directory.Exists);
    }
}
