using Microsoft.Extensions.Time.Testing;
using Moav.Simulation.Scheduling;

namespace Moav.Simulation.Tests;

public sealed class SchedulingTests
{
    private static readonly TimeSpan[] Periods = [TimeSpan.FromMilliseconds(1000), TimeSpan.FromMilliseconds(300)];
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(10);

    private static async Task<List<ScheduledEvent>> RunAsync(FakeTimeProvider time, SimulationScheduler scheduler, int count)
    {
        var events = new List<ScheduledEvent>();
        for (var i = 0; i < count; i++)
        {
            if (scheduler.IsPaused)
            {
                Assert.True(scheduler.Step(1));
            }

            var next = scheduler.NextAsync(TestContext.Current.CancellationToken);
            var deadline = DateTime.UtcNow + Patience;
            while (!next.IsCompleted)
            {
                Assert.True(DateTime.UtcNow < deadline, "No event was delivered.");
                time.Advance(TimeSpan.FromMilliseconds(1));
                await Task.Yield();
            }

            events.Add(await next);
        }

        return events;
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    public async Task Resume_drains_all_steps_even_when_consumer_stalls(int consumed)
    {
        var clock = new FakeTimeProvider();
        var scheduler = new SimulationScheduler(clock, Periods, startPaused: true);
        Assert.True(scheduler.Step(3));
        if (consumed == 1)
        {
            await scheduler.NextAsync(TestContext.Current.CancellationToken);
        }

        scheduler.Resume();
        for (var i = consumed + 1; i <= 3; i++)
        {
            var next = scheduler.NextAsync(TestContext.Current.CancellationToken);
            Assert.True(next.IsCompletedSuccessfully);
            Assert.Equal(i, (await next).Sequence);
        }

        var timed = scheduler.NextAsync(TestContext.Current.CancellationToken);
        Assert.False(timed.IsCompleted);
        clock.Advance(TimeSpan.FromMilliseconds(100));
        Assert.Equal(0, (await timed.WaitAsync(Patience, TestContext.Current.CancellationToken)).Stream);
    }

    [Fact]
    public async Task Real_accelerated_and_manual_modes_give_the_same_logical_events()
    {
        async Task<List<ScheduledEvent>> Run(double multiplier, bool manual, ClockMode mode)
        {
            var time = new FakeTimeProvider();
            var scheduler = new SimulationScheduler(time, Periods, multiplier, manual);
            Assert.Equal(mode, scheduler.Mode);
            return await RunAsync(time, scheduler, 13);
        }

        var real = await Run(1, false, ClockMode.Real);

        Assert.Equal(real, await Run(100, false, ClockMode.Accelerated));
        Assert.Equal(real, await Run(1, true, ClockMode.Manual));
        Assert.Equal(
            [300, 600, 900, 1000, 1200, 1500, 1800, 2000, 2100, 2400, 2700, 3000, 3000],
            real.Select(e => (int)e.Elapsed.TotalMilliseconds));
        Assert.Equal((0, 1), (real[^2].Stream, real[^1].Stream));
    }

    [Theory]
    [InlineData(0.1, 10_000)]
    [InlineData(1, 1000)]
    [InlineData(100, 10)]
    public async Task An_event_is_delivered_exactly_when_the_scaled_clock_reaches_it(double multiplier, int milliseconds)
    {
        var time = new FakeTimeProvider();
        var scheduler = new SimulationScheduler(time, [TimeSpan.FromSeconds(1)], multiplier);
        var next = scheduler.NextAsync(TestContext.Current.CancellationToken);

        time.Advance(TimeSpan.FromMilliseconds(milliseconds - 1));
        Assert.False(next.IsCompleted);
        time.Advance(TimeSpan.FromMilliseconds(1));

        Assert.Equal(TimeSpan.FromSeconds(1), (await next.WaitAsync(Patience, TestContext.Current.CancellationToken)).Elapsed);
    }

    [Fact]
    public async Task Pause_holds_events_and_resume_continues_where_logical_time_stopped()
    {
        var time = new FakeTimeProvider();
        var scheduler = new SimulationScheduler(time, [TimeSpan.FromSeconds(1)]);
        time.Advance(TimeSpan.FromMilliseconds(600));
        scheduler.Pause();
        time.Advance(TimeSpan.FromHours(1));
        scheduler.Resume();
        var next = scheduler.NextAsync(TestContext.Current.CancellationToken);

        time.Advance(TimeSpan.FromMilliseconds(399));
        Assert.False(next.IsCompleted);
        time.Advance(TimeSpan.FromMilliseconds(1));

        Assert.Equal(1, (await next.WaitAsync(Patience, TestContext.Current.CancellationToken)).Sequence);
    }

    [Fact]
    public async Task A_consumer_already_waiting_is_held_while_paused()
    {
        var time = new FakeTimeProvider();
        var scheduler = new SimulationScheduler(time, [TimeSpan.FromSeconds(1)]);
        var next = scheduler.NextAsync(TestContext.Current.CancellationToken);
        scheduler.Pause();
        time.Advance(TimeSpan.FromHours(1));
        Assert.False(next.IsCompleted);

        Assert.True(scheduler.Step(1));

        Assert.Equal(1, (await next.WaitAsync(Patience, TestContext.Current.CancellationToken)).Sequence);
    }

    [Fact]
    public async Task Step_needs_a_pause_and_reset_rewinds_into_the_next_generation()
    {
        var time = new FakeTimeProvider();
        var scheduler = new SimulationScheduler(time, Periods);
        Assert.False(scheduler.Step(1));
        scheduler.Pause();
        await RunAsync(time, scheduler, 3);

        Assert.Equal(2, scheduler.Reset());
        var first = Assert.Single(await RunAsync(time, scheduler, 1));

        Assert.Equal(new ScheduledEvent(1, 1, TimeSpan.FromMilliseconds(300), 2), first);
    }

    [Theory]
    [InlineData(0.09)]
    [InlineData(100.1)]
    [InlineData(double.NaN)]
    public void Speed_outside_the_bounds_is_refused(double multiplier)
    {
        var scheduler = new SimulationScheduler(new FakeTimeProvider(), Periods);

        Assert.Throws<ArgumentOutOfRangeException>(() => scheduler.SetMultiplier(multiplier));
    }

    [Fact]
    public async Task A_waiting_consumer_can_be_cancelled()
    {
        using var cancellation = new CancellationTokenSource();
        var scheduler = new SimulationScheduler(new FakeTimeProvider(), Periods, startPaused: true);
        var next = scheduler.NextAsync(cancellation.Token);

        await cancellation.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => next);
    }
}
