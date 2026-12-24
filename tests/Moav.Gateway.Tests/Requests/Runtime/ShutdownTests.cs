using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Moav.Contracts.Requests;
using Moav.Gateway.Runtime;
using Moav.Gateway.Tests.Requests.Hosting;
using Moav.Infrastructure.Sqlite.Requests;
using static Moav.Gateway.Tests.Requests.Hosting.RequestHostFactory;

namespace Moav.Gateway.Tests.Requests.Runtime;

public sealed class ShutdownTests
{
    [Fact]
    public async Task Application_stopping_closes_dispatch_before_the_active_handler_exits()
    {
        using var directory = new LedgerDirectory();
        var executor = new StubbornExecutor();
        await using var host = Create(directory, executor);
        using var client = await host.StartAsync();
        var token = TestContext.Current.CancellationToken;
        await SubmitAsync(client, Submission("first"));
        await executor.Entered.Task.WaitAsync(ProviderGatewayFactory.HangGuard, token);
        var queued = await SubmitAsync(client, Submission("second"));
        var requests = host.Services.GetRequiredService<RequestRuntime>();
        Assert.True(requests.CanExecute("demo.uav-a"));

        host.Services.GetRequiredService<IHostApplicationLifetime>().StopApplication();
        var closed = !requests.CanExecute("demo.uav-a");
        executor.Release.SetResult();
        await host.Services.GetServices<IHostedService>().OfType<ProviderHostedService>().Single().StopAsync(token);

        Assert.True(closed);
        Assert.Equal(1, executor.Calls);
        var ledger = new SqliteRequestLedger(directory.LedgerPath);
        Assert.Equal(RequestStatus.Accepted, (await ledger.GetAsync(queued, token))!.Detail.Status);
    }
}
