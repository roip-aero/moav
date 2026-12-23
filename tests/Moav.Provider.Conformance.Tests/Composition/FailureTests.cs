using System.Runtime.CompilerServices;
using Microsoft.Extensions.Time.Testing;
using Moav.Provider.Abstractions;
using Moav.Provider.Conformance.Tests.Harness;
using Moav.Provider.Demo;

namespace Moav.Provider.Conformance.Tests.Composition;

public sealed partial class CompositionTests
{
    private sealed class MutableHealth(ProviderHealthSnapshot initial) : IProviderHealth
    {
        public ProviderHealthSnapshot Current { get; set; } = initial;
        public event EventHandler<ProviderHealthSnapshot>? HealthChanged;
        public void Publish() => HealthChanged?.Invoke(this, Current);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Malformed_health_cannot_rebind_the_stream(bool empty)
    {
        await using var a = Sources.Fake("A");
        await using var b = Sources.Fake("B");
        await using var station = Sources.Fake("Station");
        var health = new MutableHealth(b.Current);
        await using var demo = new DemoProvider([Bind(DemoRole.UavA, a),
            Bind(DemoRole.UavB, b) with { Health = health }, Bind(DemoRole.Station, station)]);
        await demo.LoadCatalogAsync(Token);
        health.Current = empty ? new([]) : a.Current;
        await demo.InitializeAsync(Token);
        await demo.StartAsync(Token);
        health.Publish();
        var fault = demo.Current.Sources[1];
        Assert.Equal("demo.uav-b", fault.ProviderId);
        Assert.Equal("invalidHealth", fault.ReasonCode);
        Assert.Equal(SourceConnectivity.Faulted, fault.Connectivity);
        await using var reader = demo.ReadAsync(Token).GetAsyncEnumerator(Token);
        await b.StepAsync(Token);
        Assert.Equal("demo.uav-b", (await Next(reader)).ProviderId);
        health.Current = b.Current;
        health.Publish();
        Assert.False(demo.IsDegraded);
    }

    private sealed class GatedStream : IReportSource
    {
        public TaskCompletionSource Closing { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Finish { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public async IAsyncEnumerable<IncomingReport> ReadAsync([EnumeratorCancellation] CancellationToken cancellationToken)
        {
            try
            {
                await Task.Delay(Timeout.Infinite, cancellationToken);
                yield break;
            }
            finally
            {
                Closing.SetResult();
                await Finish.Task;
            }
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Shutdown_deadline_bounds_enumerator_cleanup(bool release)
    {
        await using var a = Sources.Fake("A");
        await using var b = Sources.Fake("B");
        await using var station = Sources.Fake("Station");
        var stream = new GatedStream();
        await using var demo = new DemoProvider([Bind(DemoRole.UavA, a),
            Bind(DemoRole.UavB, b) with { Stream = stream }, Bind(DemoRole.Station, station)]);
        await demo.InitializeAsync(Token);
        await demo.StartAsync(Token);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(Token);
        var shutdown = release ? demo.ReleaseAsync(deadline.Token) : demo.StopAsync(deadline.Token);
        try
        {
            await stream.Closing.Task.WaitAsync(Limit, Token);
            await deadline.CancelAsync();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => shutdown.WaitAsync(Limit, Token));
            if (!release)
            {
                await Assert.ThrowsAsync<InvalidOperationException>(() => demo.StartAsync(Token));
            }

            Assert.All(demo.Current.Sources, s => Assert.Equal(SourceConnectivity.Stopped, s.Connectivity));
        }
        finally
        {
            stream.Finish.TrySetResult();
        }

        if (!release)
        {
            await demo.StopAsync(Token).WaitAsync(Limit, Token);
            Assert.Equal(0, demo.ActiveWorkers);
        }
    }

    private sealed class BrokenStream(bool throws, IReportSource recovered) : IReportSource
    {
        private bool failed;
        public async IAsyncEnumerable<IncomingReport> ReadAsync([EnumeratorCancellation] CancellationToken cancellationToken)
        {
            if (failed)
            {
                await foreach (var item in recovered.ReadAsync(cancellationToken))
                {
                    yield return item;
                }

                yield break;
            }

            failed = true;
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
            Bind(DemoRole.UavB, b) with { Stream = new BrokenStream(throws, b) }, Bind(DemoRole.Station, station)],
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
        var firstA = await Next(reader);
        Assert.Equal("demo.uav-a", firstA.ProviderId);
        await station.StepAsync(Token);
        var firstStation = await Next(reader);
        Assert.Equal("demo.station", firstStation.ProviderId);
        b.Interrupt();
        b.Resume();
        await b.StepAsync(Token);
        Assert.Equal(3, demo.ActiveWorkers);
        Assert.Equal("demo.uav-b", (await Next(reader)).ProviderId);
        Assert.False(demo.IsDegraded);
        await a.StepAsync(Token);
        Assert.Equal(firstA.SourceSessionId, (await Next(reader)).SourceSessionId);
        await station.StepAsync(Token);
        Assert.Equal(firstStation.SourceSessionId, (await Next(reader)).SourceSessionId);
        await demo.StopAsync(Token);
        Assert.Equal(0, demo.ActiveWorkers);
    }
}
