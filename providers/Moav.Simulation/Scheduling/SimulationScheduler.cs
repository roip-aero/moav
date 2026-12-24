namespace Moav.Simulation.Scheduling;

/// <summary>Engine identity to record beside dataset revision, seed, start time and inputs.</summary>
public static class SimulationEngine
{
    /// <summary>Changes whenever equal inputs could give different logical events.</summary>
    public const string Version = "1";
}

/// <summary>How logical time currently advances.</summary>
public enum ClockMode
{
    Real,
    Accelerated,
    Manual,
}

/// <summary>The <see cref="Sequence"/>-th event (from 1) of one periodic stream, due at logical time <see cref="Elapsed"/>.</summary>
public sealed record ScheduledEvent(int Stream, long Sequence, TimeSpan Elapsed, long Generation);

/// <summary>
/// Delivers the events of periodic streams in logical order (time, then stream index) on an injected
/// <see cref="TimeProvider"/>. The clock mode only decides when an event is delivered, never which event comes next, so no
/// event is skipped. Thread safe: controls never block, also while a consumer waits.
/// </summary>
public sealed class SimulationScheduler
{
    public const double MinimumMultiplier = 0.1;
    public const double MaximumMultiplier = 100;
    public const int MaximumPendingSteps = 10_000;

    private static readonly TimeSpan Tolerance = TimeSpan.FromMilliseconds(1);

    private readonly Lock gate = new();
    private readonly TimeProvider time;
    private readonly TimeSpan[] periods;
    private readonly long[] delivered;
    private TaskCompletionSource changed = NewSignal();
    private long anchorTimestamp;
    private TimeSpan anchor;
    private TimeSpan position;
    private double multiplier;
    private bool paused;
    private int pendingSteps;
    private long generation = 1;

    public SimulationScheduler(
        TimeProvider time, IReadOnlyList<TimeSpan> periods, double multiplier = 1, bool startPaused = false)
    {
        ArgumentNullException.ThrowIfNull(time);
        ArgumentNullException.ThrowIfNull(periods);
        ArgumentOutOfRangeException.ThrowIfZero(periods.Count, nameof(periods));
        foreach (var period in periods)
        {
            ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(period, TimeSpan.Zero, nameof(periods));
            ArgumentOutOfRangeException.ThrowIfGreaterThan(period, TimeSpan.FromDays(1), nameof(periods));
        }

        ValidateMultiplier(multiplier);
        this.time = time;
        this.periods = [.. periods];
        delivered = new long[periods.Count];
        this.multiplier = multiplier;
        paused = startPaused;
        anchorTimestamp = time.GetTimestamp();
    }

    public ClockMode Mode
    {
        get
        {
            lock (gate)
            {
                return paused ? ClockMode.Manual : multiplier == 1 ? ClockMode.Real : ClockMode.Accelerated;
            }
        }
    }

    public bool IsPaused
    {
        get
        {
            lock (gate)
            {
                return paused;
            }
        }
    }

    public double Multiplier
    {
        get
        {
            lock (gate)
            {
                return multiplier;
            }
        }
    }

    public long Generation
    {
        get
        {
            lock (gate)
            {
                return generation;
            }
        }
    }

    /// <summary>Logical time of the last delivered event.</summary>
    public TimeSpan Position
    {
        get
        {
            lock (gate)
            {
                return position;
            }
        }
    }

    public void Pause()
    {
        lock (gate)
        {
            if (!paused)
            {
                Reanchor();
                paused = true;
                Signal();
            }
        }
    }

    public void Resume()
    {
        lock (gate)
        {
            if (paused)
            {
                anchorTimestamp = time.GetTimestamp();
                paused = false;
                pendingSteps = 0;
                Signal();
            }
        }
    }

    public void SetMultiplier(double value)
    {
        ValidateMultiplier(value);
        lock (gate)
        {
            Reanchor();
            multiplier = value;
            Signal();
        }
    }

    /// <summary>Releases the next <paramref name="count"/> events at once. Returns false while running or if the whole request cannot fit.</summary>
    public bool Step(int count)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(count);
        lock (gate)
        {
            if (!paused || count > MaximumPendingSteps - pendingSteps)
            {
                return false;
            }

            pendingSteps += count;
            Signal();
            return true;
        }
    }

    /// <summary>Rewinds to logical zero in the next generation. Pause state and speed are kept.</summary>
    public long Reset()
    {
        lock (gate)
        {
            Array.Clear(delivered);
            anchor = TimeSpan.Zero;
            position = TimeSpan.Zero;
            anchorTimestamp = time.GetTimestamp();
            pendingSteps = 0;
            generation++;
            Signal();
            return generation;
        }
    }

    /// <summary>Completes with the next event once it is due or stepped.</summary>
    public async Task<ScheduledEvent> NextAsync(CancellationToken cancellationToken = default)
    {
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Task signal;
            TimeSpan? wait = null;
            long reading;
            lock (gate)
            {
                var next = Peek();
                signal = changed.Task;
                reading = time.GetTimestamp();
                if (paused)
                {
                    if (pendingSteps > 0)
                    {
                        pendingSteps--;
                        anchor = next.Elapsed > anchor ? next.Elapsed : anchor;
                        return Deliver(next);
                    }
                }
                else
                {
                    var now = anchor + Scale(time.GetElapsedTime(anchorTimestamp, reading), multiplier);
                    if (next.Elapsed <= now)
                    {
                        return Deliver(next);
                    }

                    // Whole milliseconds, rounded up: shorter timers would fire at once and spin.
                    wait = TimeSpan.FromMilliseconds(Math.Ceiling(Scale(next.Elapsed - now, 1 / multiplier).TotalMilliseconds));
                }
            }

            if (wait is not { } delay)
            {
                await signal.WaitAsync(cancellationToken).ConfigureAwait(false);
                continue;
            }

            using var timer = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            var due = Task.Delay(delay, time, timer.Token);

            // A clock that moved while the timer was armed would make it late by that movement: measure again.
            if (time.GetElapsedTime(reading) <= Tolerance)
            {
                await Task.WhenAny(due, signal).ConfigureAwait(false);
            }

            await timer.CancelAsync().ConfigureAwait(false);
        }
    }

    private static TaskCompletionSource NewSignal() => new(TaskCreationOptions.RunContinuationsAsynchronously);

    private static TimeSpan Scale(TimeSpan value, double factor) => TimeSpan.FromTicks((long)Math.Round(value.Ticks * factor));

    private static void ValidateMultiplier(double value)
    {
        if (value is not (>= MinimumMultiplier and <= MaximumMultiplier))
        {
            throw new ArgumentOutOfRangeException(nameof(value), value, $"Speed must be {MinimumMultiplier} to {MaximumMultiplier}.");
        }
    }

    private ScheduledEvent Peek()
    {
        var stream = 0;
        var earliest = periods[0] * (delivered[0] + 1);
        for (var i = 1; i < periods.Length; i++)
        {
            var due = periods[i] * (delivered[i] + 1);
            if (due < earliest)
            {
                (stream, earliest) = (i, due);
            }
        }

        return new ScheduledEvent(stream, delivered[stream] + 1, earliest, generation);
    }

    private ScheduledEvent Deliver(ScheduledEvent next)
    {
        delivered[next.Stream]++;
        position = next.Elapsed;
        return next;
    }

    private void Reanchor()
    {
        if (!paused)
        {
            var reading = time.GetTimestamp();
            anchor += Scale(time.GetElapsedTime(anchorTimestamp, reading), multiplier);
            anchorTimestamp = reading;
        }
    }

    private void Signal()
    {
        var previous = changed;
        changed = NewSignal();
        previous.TrySetResult();
    }
}
