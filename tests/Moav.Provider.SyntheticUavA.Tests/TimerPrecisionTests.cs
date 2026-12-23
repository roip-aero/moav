using System.Diagnostics;
using System.Threading.Channels;
using Microsoft.Extensions.Time.Testing;
using Moav.Provider.Abstractions;

namespace Moav.Provider.SyntheticUavA.Tests;

/// <summary>Slot deadlines are absolute and tick-precise, whatever the clock does around the timer.</summary>
public sealed class TimerPrecisionTests
{
    [Fact]
    public async Task Fractional_advances_return_and_produce_each_slot_exactly_when_due()
    {
        await using var harness = await Harness.StartedAsync();

        // Each Advance runs behind a hang guard: a sub-millisecond remainder truncated to a zero delay spins the production
        // loop synchronously inside Advance, which then never returns.
        Assert.Equal(2, await AdvanceAsync(harness.Clock, 19_995_000)); // 1999.5 ms: slot 1; slot 2 is 0.5 ms away
        Assert.Equal(2, await AdvanceAsync(harness.Clock, 2_500)); // 1999.75 ms
        Assert.Equal(4, await AdvanceAsync(harness.Clock, 2_500)); // 2000 ms: slot 2, exactly when due
        Assert.Equal(4, await AdvanceAsync(harness.Clock, 9_999_999)); // one tick before slot 3
        Assert.Equal(6, await AdvanceAsync(harness.Clock, 1)); // 3000 ms: slot 3

        var reports = await harness.TakeAsync(6);
        Assert.Equal(Harness.SlotOrder(1, 3), reports.Select(Harness.Slot));

        async Task<long> AdvanceAsync(FakeTimeProvider clock, long ticks)
        {
            await Task.Run(() => clock.Advance(TimeSpan.FromTicks(ticks)), Harness.Token).WaitAsync(Harness.Guard, Harness.Token);
            return harness.Provider.Statistics.Emitted;
        }
    }

    [Fact]
    public async Task A_clock_moving_while_the_timer_is_armed_does_not_delay_a_due_slot()
    {
        // The clock moves 600 ms after the loop read it for slot 1 and before the timer is registered. Armed with the stale
        // relative delay (1000 ms), the timer would fire at 1600 ms and slot 1 would wait for a further advance.
        var clock = new MovingOnRegistrationTimeProvider(new FakeTimeProvider(Harness.Epoch));
        await using var provider = new SyntheticUavAProvider(new SyntheticUavAOptions { Seed = 7 }, clock);
        await provider.InitializeAsync(Harness.Token);
        clock.NextRegistrationAdvance = TimeSpan.FromMilliseconds(600);

        await provider.StartAsync(Harness.Token);
        Assert.Equal(Harness.Epoch.AddMilliseconds(600), clock.GetUtcNow());

        clock.Inner.Advance(TimeSpan.FromMilliseconds(399));
        Assert.Equal(0, provider.Statistics.Emitted);
        clock.Inner.Advance(TimeSpan.FromMilliseconds(1)); // 1000 ms: slot 1 is due; the clock stops here.

        // Delivered without another advance. The re-check after the moving registration is asynchronous, so delivery is
        // awaited behind the hang guard rather than expected inside Advance.
        Assert.Equal(Harness.SlotOrder(1, 1), (await ReadAsync(provider, 2)).Select(Harness.Slot));
        Assert.Equal(2, provider.Statistics.Emitted);
    }

    [Fact]
    public async Task A_deadline_passed_while_the_timer_is_armed_completes_the_wait_immediately()
    {
        // The clock passes slot 1's deadline during registration: the slot is produced at once, with no further advance.
        var clock = new MovingOnRegistrationTimeProvider(new FakeTimeProvider(Harness.Epoch));
        await using var provider = new SyntheticUavAProvider(new SyntheticUavAOptions { Seed = 7 }, clock);
        await provider.InitializeAsync(Harness.Token);
        clock.NextRegistrationAdvance = TimeSpan.FromMilliseconds(1500);

        await provider.StartAsync(Harness.Token);
        Assert.Equal(2, provider.Statistics.Emitted);

        clock.Inner.Advance(TimeSpan.FromMilliseconds(500)); // 2000 ms: slot 2
        Assert.Equal(4, provider.Statistics.Emitted);

        Assert.Equal(Harness.SlotOrder(1, 2), (await ReadAsync(provider, 4)).Select(Harness.Slot));
    }

    [Fact]
    public async Task A_clock_moving_during_many_consecutive_registrations_still_delivers_at_the_deadline()
    {
        // The clock moves 100 ms during CreateTimer and during each of the next five timer.Change calls (six registrations in
        // a row), then stops. The wait must keep re-arming from fresh readings until the clock stops moving, so the timer
        // ends up due exactly at slot 1's deadline; no fixed re-arm count may leave it armed late.
        var clock = new MovingOnRegistrationTimeProvider(new FakeTimeProvider(Harness.Epoch));
        await using var provider = new SyntheticUavAProvider(new SyntheticUavAOptions { Seed = 7 }, clock);
        await provider.InitializeAsync(Harness.Token);
        clock.NextRegistrationAdvance = TimeSpan.FromMilliseconds(100);
        clock.ChangeAdvance = TimeSpan.FromMilliseconds(100);
        clock.ChangeAdvancesRemaining = 5;

        await provider.StartAsync(Harness.Token);

        // Re-arms after a moving registration happen asynchronously: wait until all six registrations have moved the clock.
        await clock.ChangesRegistered.Task.WaitAsync(Harness.Guard, Harness.Token);
        Assert.Equal(Harness.Epoch.AddMilliseconds(600), clock.GetUtcNow());

        var deadline = Harness.Epoch.AddSeconds(1);
        clock.Inner.Advance(deadline - clock.GetUtcNow() - TimeSpan.FromTicks(1));
        Assert.Equal(0, provider.Statistics.Emitted);
        clock.Inner.Advance(TimeSpan.FromTicks(1)); // Exactly at the deadline, and the clock stops here.

        Assert.Equal(Harness.SlotOrder(1, 1), (await ReadAsync(provider, 2)).Select(Harness.Slot));
        Assert.Equal(2, provider.Statistics.Emitted);
    }

    [Fact]
    public async Task A_single_tick_of_clock_movement_during_registration_still_delivers_at_the_deadline()
    {
        // One tick is far less than the real time a registration takes, so a real-time tolerance would accept it and leave
        // the timer one tick past the deadline. A manually controlled clock gets no tolerance: any movement re-arms.
        var clock = new MovingOnRegistrationTimeProvider(new FakeTimeProvider(Harness.Epoch));
        await using var provider = new SyntheticUavAProvider(new SyntheticUavAOptions { Seed = 7 }, clock);
        await provider.InitializeAsync(Harness.Token);
        clock.NextRegistrationAdvance = TimeSpan.FromTicks(1);

        await provider.StartAsync(Harness.Token);
        Assert.Equal(Harness.Epoch.AddTicks(1), clock.GetUtcNow());

        clock.Inner.Advance(Harness.Epoch.AddSeconds(1) - clock.GetUtcNow()); // Exactly to the deadline; the clock stops here.

        Assert.Equal(Harness.SlotOrder(1, 1), (await ReadAsync(provider, 2)).Select(Harness.Slot));
        Assert.Equal(2, provider.Statistics.Emitted);
    }

    [Fact]
    public async Task On_the_system_clock_slots_follow_the_grid_and_are_never_produced_ahead_of_time()
    {
        // Smoke test of the real-timer paths (registration leeway, early fires, sub-millisecond round-up): production keeps
        // going on a 5 ms period, nothing is produced before it is due, and nothing hangs.
        var period = TimeSpan.FromMilliseconds(5);
        await using var provider = new SyntheticUavAProvider(new SyntheticUavAOptions { Seed = 7, IntervalMs = 5 });
        await provider.InitializeAsync(Harness.Token);
        await provider.StartAsync(Harness.Token);

        var received = new List<(IncomingReport Report, DateTimeOffset At)>();
        await using (var reader = provider.ReadAsync(Harness.Token).GetAsyncEnumerator(Harness.Token))
        {
            while (received.Count < 40 && await reader.MoveNextAsync().AsTask().WaitAsync(Harness.Guard, Harness.Token))
            {
                received.Add((reader.Current, DateTimeOffset.UtcNow));
            }
        }

        Assert.Equal(40, received.Count);
        var start = received[0].Report.SourceTimestamp!.Value - period;
        for (var i = 0; i < received.Count; i++)
        {
            var (report, at) = received[i];
            var slot = (i / 2) + 1;
            Assert.Equal($"{Harness.Entities[i % 2]}-{slot}", report.ObservationId);
            Assert.Equal(start + (period * slot), report.SourceTimestamp);
            Assert.True(report.SourceTimestamp <= at, $"{report.ObservationId} at {report.SourceTimestamp:O} was received at {at:O}.");
        }
    }

    [Fact]
    public async Task A_clock_moving_on_every_registration_waits_efficiently_until_the_deadline()
    {
        var tick = TimeSpan.FromTicks(1);
        var clock = new MovingOnRegistrationTimeProvider(new FakeTimeProvider(Harness.Epoch))
        {
            NextRegistrationAdvance = tick,
            ChangeAdvance = tick,
            ChangeAdvancesRemaining = int.MaxValue,
        };
        var retries = new RetryClock();
        await using var provider = new SyntheticUavAProvider(new SyntheticUavAOptions { Seed = 7 }, clock, retries);
        await provider.InitializeAsync(Harness.Token);
        await provider.StartAsync(Harness.Token);

        // Drive both clocks to each scheduled retry. A fixed 1 ms poll exhausts this budget after just 10 ms.
        var deadline = Harness.Epoch + provider.Period;
        for (var checks = 1; ; checks++)
        {
            Assert.InRange(checks, 1, 10);
            var delay = await retries.Delays.Reader.ReadAsync(Harness.Token).AsTask().WaitAsync(Harness.Guard, Harness.Token);
            var remaining = deadline - clock.GetUtcNow();
            if (delay >= remaining)
            {
                clock.Inner.Advance(remaining);
                retries.Advance(delay); // The source clock stops exactly at the deadline, one tick before its timer.
                break;
            }

            clock.Inner.Advance(delay);
            retries.Advance(delay);
        }

        Assert.Equal(Harness.SlotOrder(1, 1), (await ReadAsync(provider, 2)).Select(Harness.Slot));
    }

    private sealed class RetryClock : FakeTimeProvider
    {
        public Channel<TimeSpan> Delays { get; } = Channel.CreateUnbounded<TimeSpan>();

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            var timer = base.CreateTimer(callback, state, dueTime, period);
            Delays.Writer.TryWrite(dueTime);
            return timer;
        }
    }

    [Fact]
    public async Task A_continuously_advancing_injected_clock_cannot_stall_start_stop_or_dispose()
    {
        // Review regression: a non-system clock that moves on every read never shows an unchanged registration. Re-arming in
        // an inline loop would spin until each deadline and keep producing inside StartAsync until the buffer is full
        // (16 slots of 500 ms, about 8 s, here). Lifecycle calls must return promptly and reports still arrive in slot order.
        var period = TimeSpan.FromMilliseconds(500);
        await using var provider = new SyntheticUavAProvider(
            new SyntheticUavAOptions { Seed = 7, IntervalMs = 500 }, new AlwaysAdvancingTimeProvider());
        await provider.InitializeAsync(Harness.Token);

        await Promptly(() => provider.StartAsync(Harness.Token));
        var reports = await ReadAsync(provider, 4);
        await Promptly(() => provider.StopAsync(Harness.Token));
        await Promptly(() => provider.DisposeAsync().AsTask());

        var start = reports[0].SourceTimestamp!.Value - period;
        for (var i = 0; i < reports.Count; i++)
        {
            var slot = (i / 2) + 1;
            Assert.Equal($"{Harness.Entities[i % 2]}-{slot}", reports[i].ObservationId);
            Assert.Equal(start + (period * slot), reports[i].SourceTimestamp);
        }

        // Synchronous lifecycle calls run on a separate thread, so a call that never returns fails the guard instead of
        // hanging the test.
        static Task Promptly(Func<Task> call) =>
            Task.Run(call, Harness.Token).WaitAsync(TimeSpan.FromSeconds(2), Harness.Token);
    }

    private static async Task WaitForAsync(Func<bool> condition)
    {
        using var guard = CancellationTokenSource.CreateLinkedTokenSource(Harness.Token);
        guard.CancelAfter(Harness.Guard);
        while (!condition())
        {
            await Task.Delay(TimeSpan.FromMilliseconds(1), guard.Token);
        }
    }

    private static async Task<List<IncomingReport>> ReadAsync(SyntheticUavAProvider provider, int count)
    {
        var reports = new List<IncomingReport>(count);
        await using var reader = provider.ReadAsync(Harness.Token).GetAsyncEnumerator(Harness.Token);
        while (reports.Count < count && await reader.MoveNextAsync().AsTask().WaitAsync(Harness.Guard, Harness.Token))
        {
            reports.Add(reader.Current);
        }

        // The channel write can release the reader before the producer increments its counter.
        await WaitForAsync(() => provider.Statistics.Emitted >= count);
        return reports;
    }

    /// <summary>
    /// A clock that is not <see cref="TimeProvider.System"/> and advances on every read: real elapsed time, but at least one
    /// tick past the previous reading, so no two readings are ever equal while it still runs at real-time rate. Timers are
    /// the default (real) <see cref="TimeProvider"/> timers.
    /// </summary>
    private sealed class AlwaysAdvancingTimeProvider : TimeProvider
    {
        private readonly long origin = Stopwatch.GetTimestamp();
        private long last;

        public override DateTimeOffset GetUtcNow()
        {
            while (true)
            {
                var previous = Interlocked.Read(ref last);
                var next = Math.Max(Stopwatch.GetElapsedTime(origin).Ticks, previous + 1);
                if (Interlocked.CompareExchange(ref last, next, previous) == previous)
                {
                    return Harness.Epoch + TimeSpan.FromTicks(next);
                }
            }
        }
    }

    /// <summary>
    /// Delegates to <see cref="Inner"/>, but can move the clock inside <c>CreateTimer</c> and <c>ITimer.Change</c> before the
    /// inner registration, i.e. after the caller has read the clock.
    /// </summary>
    private sealed class MovingOnRegistrationTimeProvider(FakeTimeProvider inner) : TimeProvider
    {
        public FakeTimeProvider Inner { get; } = inner;

        /// <summary>Advanced once, by the next <c>CreateTimer</c>, after the caller has read the clock.</summary>
        public TimeSpan NextRegistrationAdvance { get; set; }

        /// <summary>Advanced by each <c>ITimer.Change</c> call while <see cref="ChangeAdvancesRemaining"/> is positive.</summary>
        public TimeSpan ChangeAdvance { get; set; }

        public int ChangeAdvancesRemaining { get; set; }

        public TaskCompletionSource ChangesRegistered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public override DateTimeOffset GetUtcNow() => Inner.GetUtcNow();

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            var advance = NextRegistrationAdvance;
            NextRegistrationAdvance = TimeSpan.Zero;
            if (advance > TimeSpan.Zero)
            {
                Inner.Advance(advance);
            }

            return new MovingTimer(this, Inner.CreateTimer(callback, state, dueTime, period));
        }

        private sealed class MovingTimer(MovingOnRegistrationTimeProvider owner, ITimer inner) : ITimer
        {
            public bool Change(TimeSpan dueTime, TimeSpan period)
            {
                if (owner.ChangeAdvancesRemaining > 0)
                {
                    owner.ChangeAdvancesRemaining--;
                    owner.Inner.Advance(owner.ChangeAdvance);
                }

                var registered = inner.Change(dueTime, period);
                if (registered && owner.ChangeAdvancesRemaining == 0)
                {
                    owner.ChangesRegistered.TrySetResult();
                }

                return registered;
            }

            public void Dispose() => inner.Dispose();

            public ValueTask DisposeAsync() => inner.DisposeAsync();
        }
    }
}
