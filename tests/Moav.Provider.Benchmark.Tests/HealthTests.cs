using Moav.Provider.Abstractions;

namespace Moav.Provider.Benchmark.Tests;

/// <summary>The bounded health backlog.</summary>
public sealed class HealthTests
{
    [Fact]
    public async Task Blocked_health_subscriber_receives_only_the_latest_pending_state()
    {
        await using var h = await Harness.StartedAsync();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var release = new ManualResetEventSlim();
        var received = new List<ProviderHealthSnapshot>();
        h.Provider.HealthChanged += (_, snapshot) =>
        {
            received.Add(snapshot);
            entered.TrySetResult();
            release.Wait(Harness.Guard, Harness.Token);
        };
        var first = Task.Run(() => h.Provider.StopAsync(Harness.Token), Harness.Token);
        await entered.Task.WaitAsync(Harness.Guard, Harness.Token);
        try
        {
            for (var i = 0; i < 100; i++)
            {
                await h.Provider.StartAsync(Harness.Token);
                await h.Provider.StopAsync(Harness.Token);
            }
        }
        finally
        {
            release.Set();
        }

        await first;
        Assert.Equal(199, h.Provider.SkippedHealthTransitions);
        Assert.Equal(2, received.Count);
        Assert.Same(h.Provider.Current, received[^1]);
    }
}
