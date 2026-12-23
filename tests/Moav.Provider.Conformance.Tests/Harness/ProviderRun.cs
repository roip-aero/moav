using Moav.Provider.Abstractions;

namespace Moav.Provider.Conformance.Tests.Harness;

internal sealed record ProviderRun(
    IMetadataProvider Metadata,
    IReportSource Stream,
    IProviderLifecycle Lifecycle,
    IProviderHealth Health,
    Func<CancellationToken, Task> Advance,
    int ReportsPerTick) : IAsyncDisposable
{
    public async Task VerifyStopBeforeStartAsync(CancellationToken token)
    {
        await Lifecycle.InitializeAsync(token);
        await using var reader = Stream.ReadAsync(token).GetAsyncEnumerator(token);
        var pending = reader.MoveNextAsync().AsTask();
        Assert.False(pending.IsCompleted);
        await Lifecycle.StopAsync(token);
        Assert.False(await pending.WaitAsync(TimeSpan.FromSeconds(5), token));
        Assert.All(Health.Current.Sources, s => Assert.Equal(SourceConnectivity.Stopped, s.Connectivity));
        await Lifecycle.StartAsync(token);
        await using var restarted = Stream.ReadAsync(token).GetAsyncEnumerator(token);
        await TickAsync(restarted, token);
    }

    public async Task StartAsync(CancellationToken token)
    {
        await Lifecycle.InitializeAsync(token);
        await Lifecycle.StartAsync(token);
    }

    public async Task<IncomingReport[]> TickAsync(IAsyncEnumerator<IncomingReport> reader, CancellationToken token)
    {
        await Advance(token).WaitAsync(TimeSpan.FromSeconds(10), token);
        var batch = new IncomingReport[ReportsPerTick];
        for (var i = 0; i < batch.Length; i++)
        {
            Assert.True(await reader.MoveNextAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(10), token));
            batch[i] = reader.Current;
        }

        return batch;
    }

    public ValueTask DisposeAsync() => Lifecycle.DisposeAsync();
}
