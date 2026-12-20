using Microsoft.Extensions.Time.Testing;

namespace Moav.Provider.SyntheticUavA.Tests;

public class EarlyTimerTests
{
    [Fact]
    public async Task Timer_firing_early_never_produces_a_source_time_in_the_future()
    {
        var clock = new EarlyTimeProvider(new FakeTimeProvider(Harness.Epoch), TimeSpan.FromMilliseconds(1));
        await using var provider = new SyntheticUavAProvider(new SyntheticUavAOptions { Seed = 3 }, clock);
        await provider.InitializeAsync(Harness.Token);
        await provider.StartAsync(Harness.Token);
        var reader = provider.ReadAsync(Harness.Token).GetAsyncEnumerator(Harness.Token);
        var next = reader.MoveNextAsync().AsTask(); // Attach the reader to this session before time advances.

        // Each timer fires 1 ms before it is due. FakeTimeProvider runs timer callbacks synchronously inside Advance,
        // so the clock reading right after a step that emitted reports is their production time.
        var producedAt = new List<DateTimeOffset>();
        for (var i = 0; i < 5_000; i++)
        {
            clock.Inner.Advance(TimeSpan.FromMilliseconds(1));
            while (producedAt.Count < provider.Statistics.Emitted)
            {
                producedAt.Add(clock.GetUtcNow());
            }
        }

        await provider.StopAsync(Harness.Token);
        var reports = new List<Abstractions.IncomingReport>();
        while (await next.WaitAsync(Harness.Guard, Harness.Token))
        {
            reports.Add(reader.Current);
            next = reader.MoveNextAsync().AsTask();
        }

        Assert.Equal(10, reports.Count); // 5 periods x 2 entities.
        Assert.Equal(reports.Count, producedAt.Count);
        for (var k = 0; k < reports.Count; k++)
        {
            var source = reports[k].SourceTimestamp!.Value;
            Assert.True(source <= producedAt[k], $"source {source:O} is after production time {producedAt[k]:O}");
            Assert.Equal(0, (source - Harness.Epoch).Ticks % TimeSpan.FromSeconds(1).Ticks);
        }

        await reader.DisposeAsync();
    }

    /// <summary>Delegates to <see cref="Inner"/> but schedules every timer <c>lead</c> before it is due.</summary>
    private sealed class EarlyTimeProvider(FakeTimeProvider inner, TimeSpan lead) : TimeProvider
    {
        public FakeTimeProvider Inner { get; } = inner;

        public override DateTimeOffset GetUtcNow() => Inner.GetUtcNow();

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period) =>
            new EarlyTimer(Inner.CreateTimer(callback, state, Early(dueTime), period), lead);

        private TimeSpan Early(TimeSpan due) => due == Timeout.InfiniteTimeSpan || due <= lead ? due : due - lead;

        private sealed class EarlyTimer(ITimer inner, TimeSpan lead) : ITimer
        {
            public bool Change(TimeSpan dueTime, TimeSpan period) =>
                inner.Change(dueTime == Timeout.InfiniteTimeSpan || dueTime <= lead ? dueTime : dueTime - lead, period);

            public void Dispose() => inner.Dispose();

            public ValueTask DisposeAsync() => inner.DisposeAsync();
        }
    }
}
