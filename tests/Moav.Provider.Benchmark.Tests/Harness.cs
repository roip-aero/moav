using Microsoft.Extensions.Time.Testing;
using Moav.Provider.Abstractions;

namespace Moav.Provider.Benchmark.Tests;

/// <summary>A benchmark source on manually controlled time plus its single reader, with hang guards.</summary>
internal sealed class Harness : IAsyncDisposable
{
    public static readonly TimeSpan Guard = TimeSpan.FromSeconds(30);

    public static readonly DateTimeOffset Epoch = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);

    private IAsyncEnumerator<IncomingReport>? reader;
    private Task<bool>? pending;

    public Harness(BenchmarkOptions? options = null)
    {
        Provider = new BenchmarkProvider(options, Clock);
    }

    public FakeTimeProvider Clock { get; } = new(Epoch);

    public BenchmarkProvider Provider { get; }

    public static CancellationToken Token => TestContext.Current.CancellationToken;

    public BenchmarkStatistics Statistics => Provider.GetStatistics();

    public static async Task<Harness> StartedAsync(BenchmarkOptions? options = null)
    {
        var harness = new Harness(options);
        await harness.Provider.InitializeAsync(Token);
        await harness.Provider.StartAsync(Token);
        return harness;
    }

    public Task<bool> MoveNext()
    {
        reader ??= Provider.ReadAsync(Token).GetAsyncEnumerator(Token);
        return pending ??= reader.MoveNextAsync().AsTask();
    }

    public async Task<List<IncomingReport>> TakeAsync(int count)
    {
        var reports = new List<IncomingReport>(count);
        for (var i = 0; i < count; i++)
        {
            var moved = await MoveNext().WaitAsync(Guard, Token);
            pending = null;
            Assert.True(moved, "The reader completed while a report was expected.");
            reports.Add(reader!.Current);
        }

        return reports;
    }

    public static async Task EventuallyAsync(Func<bool> condition)
    {
        using var guard = CancellationTokenSource.CreateLinkedTokenSource(Token);
        guard.CancelAfter(Guard);
        while (!condition())
        {
            await Task.Delay(1, guard.Token);
        }
    }

    public async ValueTask DisposeAsync()
    {
        await Provider.DisposeAsync();
        if (reader is not null)
        {
            if (pending is not null)
            {
                await pending.WaitAsync(Guard, CancellationToken.None);
            }

            await reader.DisposeAsync();
        }
    }
}
