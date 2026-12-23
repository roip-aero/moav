using System.Runtime.CompilerServices;
using Microsoft.Extensions.Time.Testing;
using Moav.Provider.Abstractions;
using Moav.Provider.Conformance.Tests.Harness;
using Moav.Provider.Demo;

namespace Moav.Provider.Conformance.Tests.Composition;

public sealed partial class CompositionTests
{
    private sealed class BrokenStream(bool throws) : IReportSource
    {
        public async IAsyncEnumerable<IncomingReport> ReadAsync([EnumeratorCancellation] CancellationToken cancellationToken)
        {
            await Task.Yield();
            if (throws)
            {
                throw new IOException("Scripted interruption");
            }

            yield break;
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Unexpected_end_faults_only_the_failed_origin(bool throws)
    {
        await using var a = Sources.Fake("A");
        await using var b = Sources.Fake("B");
        await using var station = Sources.Fake("Station");
        await using var demo = new DemoProvider([Bind(DemoRole.UavA, a),
            Bind(DemoRole.UavB, b) with { Stream = new BrokenStream(throws) }, Bind(DemoRole.Station, station)],
            clock: new FakeTimeProvider(Sources.Epoch));
        var failed = new TaskCompletionSource<SourceHealth>(TaskCreationOptions.RunContinuationsAsynchronously);
        demo.HealthChanged += (_, health) =>
        {
            if (health.Sources[1].Connectivity == SourceConnectivity.Faulted)
            {
                failed.TrySetResult(health.Sources[1]);
            }
        };
        await demo.InitializeAsync(Token);
        await demo.StartAsync(Token);
        var fault = await failed.Task.WaitAsync(Limit, Token);
        Assert.Equal("demo.uav-b", fault.ProviderId);
        Assert.Equal(Sources.Epoch, fault.ChangedAt);
        Assert.True(demo.IsDegraded);
        await using var reader = demo.ReadAsync(Token).GetAsyncEnumerator(Token);
        await a.StepAsync(Token);
        Assert.Equal("demo.uav-a", (await Next(reader)).ProviderId);
        await station.StepAsync(Token);
        Assert.Equal("demo.station", (await Next(reader)).ProviderId);
        await demo.StopAsync(Token);
        Assert.Equal(0, demo.ActiveWorkers);
    }
}
