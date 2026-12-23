using System.Threading.Channels;
using Moav.Provider.Abstractions;
using Moav.Provider.Conformance.Tests.Fakes;
using Moav.Provider.Conformance.Tests.Harness;
using Moav.Provider.Demo;

namespace Moav.Provider.Conformance.Tests.Composition;

public sealed partial class CompositionTests
{
    private static readonly TimeSpan Limit = TimeSpan.FromSeconds(5);

    private sealed class Trio : IAsyncDisposable
    {
        public ControlledSource A { get; } = Sources.Fake("A");
        public ControlledSource B { get; } = Sources.Fake("B");
        public ControlledSource Station { get; } = Sources.Fake("Station");
        public DemoProvider Demo { get; }

        public Trio()
        {
            Demo = new([Bind(DemoRole.Station, Station), Bind(DemoRole.UavB, B), Bind(DemoRole.UavA, A)], 2);
        }

        public ValueTask DisposeAsync() => Demo.DisposeAsync();
    }

    private static async Task<IncomingReport> Next(IAsyncEnumerator<IncomingReport> reader)
    {
        Assert.True(await reader.MoveNextAsync().AsTask().WaitAsync(Limit, Token));
        return reader.Current;
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Ready_sources_rotate_in_role_order_and_keep_fifo(bool includeB)
    {
        await using var trio = new Trio();
        await trio.Demo.InitializeAsync(Token);
        // Gate all pumps at Start. Each scripted output holds exactly two slots.
        ControlledSource[] ready = includeB ? [trio.A, trio.B, trio.Station] : [trio.A, trio.Station];
        foreach (var source in ready)
        {
            await source.StartAsync(Token);
            await source.BurstAsync(2, Token);
        }

        await trio.Demo.StartAsync(Token);
        await using var reader = trio.Demo.ReadAsync(Token).GetAsyncEnumerator(Token);
        foreach (var slot in new[] { "slot-1", "slot-2" })
        {
            foreach (var source in ready)
            {
                var report = await Next(reader);
                Assert.Equal(source.Current.Sources[0].ProviderId, report.ProviderId);
                Assert.Equal(slot, report.ObservationId);
            }
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Full_queue_backpressures_only_its_writer_and_shutdown_joins_pumps(bool cancel)
    {
        await using var trio = new Trio();
        await trio.Demo.InitializeAsync(Token);
        await trio.Demo.StartAsync(Token);
        await using var reader = trio.Demo.ReadAsync(Token).GetAsyncEnumerator(Token);
        await trio.A.StepAsync(Token);
        await Next(reader);
        // Two adapter slots plus two scripted slots. The next write must wait.
        await trio.A.BurstAsync(4, Token).WaitAsync(Limit, Token);
        using var writer = CancellationTokenSource.CreateLinkedTokenSource(Token);
        var blocked = trio.A.StepAsync(writer.Token);
        Assert.False(blocked.IsCompleted);
        await trio.B.StepAsync(Token);
        await trio.Station.StepAsync(Token);
        await trio.B.BurstAsync(3, Token).WaitAsync(Limit, Token);
        await trio.Station.BurstAsync(3, Token).WaitAsync(Limit, Token);
        Assert.Equal("demo.uav-b", (await Next(reader)).ProviderId);
        Assert.Equal("demo.station", (await Next(reader)).ProviderId);
        Assert.False(blocked.IsCompleted);
        if (cancel)
        {
            await writer.CancelAsync();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => blocked.WaitAsync(Limit, Token));
            Assert.Equal(5, trio.A.Counts.Emitted);
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
                trio.Demo.ReleaseAsync(new CancellationToken(true)).WaitAsync(Limit, Token));
        }
        else
        {
            await trio.DisposeAsync().AsTask().WaitAsync(Limit, Token);
            await Assert.ThrowsAsync<ChannelClosedException>(() => blocked.WaitAsync(Limit, Token));
        }

        // An expired deadline returns before asynchronous enumerator cleanup finishes.
        if (cancel)
        {
            Assert.True(SpinWait.SpinUntil(() => trio.Demo.ActiveWorkers == 0, Limit));
        }

        Assert.Equal(0, trio.Demo.ActiveWorkers);
    }
}
