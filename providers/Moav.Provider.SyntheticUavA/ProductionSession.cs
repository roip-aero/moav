using System.Diagnostics;
using System.Threading.Channels;
using Moav.Provider.Abstractions;

namespace Moav.Provider.SyntheticUavA;

/// <summary>
/// One simulation session (one lifecycle start). An asynchronous production loop produces every slot in order: slot 1 for
/// each entity in catalog order, then slot 2, and so on, with source time <c>start + slot × period</c>. Report content is
/// therefore a pure function of seed, catalog and slot, independent of when the reader consumes.
/// </summary>
/// <remarks>
/// <para>Timing: the loop waits on the injected <see cref="TimeProvider"/> for each slot's absolute deadline, with tick
/// precision, and never produces a slot earlier (see <see cref="WaitUntilAsync"/>). A late timer, or a loop that was held up by
/// backpressure, catches up by producing the missed slots in order; it never jumps to the latest slot.</para>
/// <para>Backpressure means waiting, never skipping: when the bounded buffer is full, production of the next report waits for
/// room and then resumes, so source time may lag the clock while the reader is slow. No report is ever skipped or discarded
/// while the session runs.</para>
/// </remarks>
internal sealed class ProductionSession : IProductionSession, IDisposable
{
    private readonly TimeProvider time;
    private readonly TimeProvider retryClock;
    private readonly bool systemClock;
    private readonly DateTimeOffset start;
    private readonly TimeSpan period;
    private readonly EntityGenerator[] generators;
    private readonly ProductionCounters counters;
    private readonly Action<IProductionSession> commitFault;
    private readonly Action<IProductionSession> onFault;
    private readonly Channel<IncomingReport> reports;
    private static readonly TimeSpan Millisecond = TimeSpan.FromMilliseconds(1);

    private static readonly TimeSpan MaxRecheckPause = TimeSpan.FromSeconds(1);

    private readonly CancellationTokenSource stopping = new();
    private int stopped;
    private volatile bool abandoned;

    public ProductionSession(
        string id,
        TimeProvider time,
        TimeProvider retryClock,
        TimeSpan period,
        int capacity,
        IEnumerable<EntityGenerator> generators,
        ProductionCounters counters,
        Action<IProductionSession> commitFault,
        Action<IProductionSession> onFault)
    {
        this.commitFault = commitFault;
        this.onFault = onFault;
        Id = id;
        this.time = time;
        this.retryClock = retryClock;
        systemClock = ReferenceEquals(time, TimeProvider.System);
        this.period = period;
        this.generators = [.. generators];
        this.counters = counters;
        start = time.GetUtcNow();
        reports = Channel.CreateBounded<IncomingReport>(new BoundedChannelOptions(capacity)
        {
            SingleReader = true,
            SingleWriter = true,
            FullMode = BoundedChannelFullMode.Wait,
        });
    }

    /// <summary>Source session ID stamped on every report of this session.</summary>
    public string Id { get; }

    public ChannelReader<IncomingReport> Reports => reports.Reader;

    /// <summary>True after release: the reader must stop without draining buffered reports.</summary>
    public bool Abandoned => abandoned;

    /// <summary>
    /// Starts the production loop. It runs synchronously up to its first wait, so the timer for slot 1 exists when this returns.
    /// </summary>
    public Task Start()
    {
        var loop = RunAsync(stopping.Token);
        // Later faults belong to the reader and health stream. Only surface a failure already observed during startup.
        return loop.IsCompletedSuccessfully && loop.Result is { } failure
            ? Task.FromException(failure)
            : Task.CompletedTask;
    }

    /// <summary>Stops production. Reports already buffered stay readable; the reader completes after draining them.</summary>
    public void Stop()
    {
        if (Interlocked.Exchange(ref stopped, 1) != 0)
        {
            return;
        }

        // Cancel first: the loop treats a closed buffer as a stop only once cancellation is visible.
        stopping.Cancel();
        reports.Writer.TryComplete();
    }

    /// <summary>Stops production and tells the reader to finish immediately, abandoning buffered reports.</summary>
    public void Abandon()
    {
        abandoned = true;
        Stop();
    }

    public void Dispose()
    {
        Abandon();
        stopping.Dispose();
    }

    private async Task<Exception?> RunAsync(CancellationToken stop)
    {
        try
        {
            for (var slot = 1L; ; slot++)
            {
                var due = start + (period * slot);

                // Never produce a slot before it is due. A slot that is already due (late timer, or time lost waiting for
                // room) is produced without waiting.
                await WaitUntilAsync(due, stop).ConfigureAwait(false);

                foreach (var generator in generators)
                {
                    var report = generator.Next(Id, slot, due);
                    if (!reports.Writer.TryWrite(report))
                    {
                        // Buffer full: wait for the reader instead of skipping the sample (slow cooperative producer).
                        counters.Waited();
                        await reports.Writer.WriteAsync(report, stop).ConfigureAwait(false);
                    }

                    counters.Emitted();
                }
            }
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested)
        {
            // Stopped while waiting for a slot or for room.
        }
        catch (ChannelClosedException) when (stop.IsCancellationRequested)
        {
            // Stop completed the buffer between the cancellation check and the write.
        }
        catch (Exception exception)
        {
            // Fault the session. The provider's fault state is committed first (synchronously, for this session only), so a
            // reader that observes the exception below and restarts at once finds the provider stopped and gets a new
            // session that no later fault callback can touch.
            Interlocked.Exchange(ref stopped, 1);
            CommitFault();

            // The reader observes the exception after buffered reports.
            reports.Writer.TryComplete(exception);

            // Health subscribers are notified off the production thread, outside the provider's lock.
            ThreadPool.QueueUserWorkItem(static s => s.NotifyFault(), this, preferLocal: false);
            return exception;
        }

        return null;
    }

    // Runs on the production thread before the fault is exposed. Must not throw: the notification path retries the commit.
    private void CommitFault()
    {
        try
        {
            commitFault(this);
        }
#pragma warning disable CA1031 // Deliberately broad: the fault must still reach the reader.
        catch (Exception)
        {
        }
#pragma warning restore CA1031
    }

    // Runs on the thread pool: nothing may escape it, or the host process would terminate (ADR-004 failure isolation).
    // The channel is already completed with the fault, so the reader still observes it even if notification fails.
    private void NotifyFault()
    {
        try
        {
            onFault(this);
        }
#pragma warning disable CA1031 // Deliberately broad: an escaping exception here would crash the host.
        catch (Exception)
        {
        }
#pragma warning restore CA1031
    }

    /// <summary>Completes once the clock has reached <paramref name="deadline"/>; completes synchronously if it already has.</summary>
    /// <remarks>
    /// <para>Invariant: a wait never completes before its deadline, and with a stopped clock it never needs a further advance
    /// once <c>now &gt;= deadline</c>.</para>
    /// <para>The wait is armed with a <see cref="TimeProvider"/> timer and the exact remaining time, so sub-millisecond
    /// remainders keep their precision (<see cref="Task.Delay(TimeSpan, TimeProvider)"/> would truncate them to zero and spin a
    /// manually advanced clock forever). Completion is always decided by re-reading the clock, never by the timer alone.</para>
    /// <para>Registration race: a relative timer is due at <c>registration time + due</c>, so a clock that moves between
    /// reading it and registering arms the timer late by that movement. The clock is therefore read again after every
    /// registration: a passed deadline completes the wait at once; an unchanged clock means the timer is due exactly at the
    /// deadline, and the wait awaits it; a clock that moved (even by a single tick) is re-checked and the timer re-armed from
    /// a fresh reading. That re-check is asynchronous and cancellation-aware: it happens when the possibly late timer fires
    /// or after a real-time pause, whichever is first. Consecutive moving registrations back off exponentially to avoid
    /// polling a running clock every millisecond. The cap bounds recovery time if a manual clock stops at the deadline.
    /// A manually advanced clock therefore
    /// converges on an exact timer as soon as one registration happens with the clock unchanged (scheduling never depends on
    /// real execution speed), and a clock that advances continuously cannot make the wait spin or hold up its caller.</para>
    /// <para>The only tolerance is for <see cref="TimeProvider.System"/> (checked by reference), which always moves a little:
    /// there, movement no larger than the real time the registration took (measured with <see cref="Stopwatch"/>) is the clock
    /// simply running. Its timer is then late by at most that one registration's duration, microseconds and far below timer
    /// resolution, and the running clock reaches it anyway.</para>
    /// <para>A timer armed for less than a millisecond that fires before the deadline (real timers round such dues down to
    /// zero) is re-armed for the remainder rounded up to a whole millisecond, so the wait never busy-loops. Other early fires
    /// re-arm with the exact remainder.</para>
    /// <para>An exactly armed timer completes the wait inline, so with a manually advanced clock production runs inside the
    /// advance.</para>
    /// </remarks>
    private async Task WaitUntilAsync(DateTimeOffset deadline, CancellationToken stop)
    {
        var signal = new TimerSignal();
        ITimer? timer = null;
        try
        {
            var roundUp = false;
            var pause = Millisecond;
            while (true)
            {
                stop.ThrowIfCancellationRequested();
                var registering = Stopwatch.GetTimestamp();
                var now = time.GetUtcNow();
                if (now >= deadline)
                {
                    return;
                }

                var due = Due(deadline - now, roundUp);
                var fired = signal.Arm();
                if (timer is null)
                {
                    timer = time.CreateTimer(static state => ((TimerSignal)state!).Fire(), signal, due, Timeout.InfiniteTimeSpan);
                }
                else
                {
                    timer.Change(due, Timeout.InfiniteTimeSpan);
                }

                var armedAt = time.GetUtcNow();
                if (armedAt >= deadline)
                {
                    return;
                }

                if (armedAt == now || (systemClock && armedAt - now <= Stopwatch.GetElapsedTime(registering)))
                {
                    // Armed exactly (or, on the system clock, late by at most this registration's duration).
                    using (stop.Register(static state => ((TimerSignal)state!).Cancel(), signal))
                    {
                        await fired.ConfigureAwait(false);
                    }

                    // Only observed if the loop runs again, i.e. the timer fired before the deadline.
                    roundUp = due < Millisecond;
                    pause = Millisecond;
                }
                else
                {
                    // Keep the injected timer live during backoff so it can wake us at the deadline.
                    using var retry = CancellationTokenSource.CreateLinkedTokenSource(stop);
                    var remaining = CeilingToMillisecond(deadline - armedAt);
                    var delay = Task.Delay(pause < remaining ? pause : remaining, retryClock, retry.Token);
                    if (await Task.WhenAny(fired, delay).ConfigureAwait(false) == fired)
                    {
                        retry.Cancel();
                        roundUp = due < Millisecond;
                        pause = Millisecond;
                    }
                    else
                    {
                        pause = TimeSpan.FromTicks(Math.Min(pause.Ticks * 4, MaxRecheckPause.Ticks));
                    }
                }
            }
        }
        finally
        {
            timer?.Dispose();
        }
    }

    private static TimeSpan Due(TimeSpan remaining, bool roundUp) => roundUp ? CeilingToMillisecond(remaining) : remaining;

    private static TimeSpan CeilingToMillisecond(TimeSpan value) => TimeSpan.FromTicks(
        (value.Ticks + TimeSpan.TicksPerMillisecond - 1) / TimeSpan.TicksPerMillisecond * TimeSpan.TicksPerMillisecond);

    /// <summary>
    /// Completion source for the current arm of a wait's timer. A late fire of an earlier arm completes the current one early,
    /// which is harmless: completion is decided by re-reading the clock.
    /// </summary>
    private sealed class TimerSignal
    {
        private volatile TaskCompletionSource current = new();

        // Default options: the timer callback continues the wait inline, so a manual clock produces inside its advance.
        public Task Arm()
        {
            var next = new TaskCompletionSource();
            current = next;
            return next.Task;
        }

        public void Fire() => current.TrySetResult();

        public void Cancel() => current.TrySetCanceled();
    }
}

/// <summary>Thread-safe production and diagnostic counters shared by all sessions of a provider.</summary>
internal sealed class ProductionCounters
{
    private long emitted;
    private long waits;
    private long healthHandlerFailures;
    private Exception? lastHealthHandlerFailure;

    public Exception? LastHealthHandlerFailure => Volatile.Read(ref lastHealthHandlerFailure);

    public void Emitted() => Interlocked.Increment(ref emitted);

    public void Waited() => Interlocked.Increment(ref waits);

    public void HealthHandlerFailed(Exception exception)
    {
        Volatile.Write(ref lastHealthHandlerFailure, exception);
        Interlocked.Increment(ref healthHandlerFailures);
    }

    public SyntheticUavAStatistics Snapshot() =>
        new(Interlocked.Read(ref emitted), Interlocked.Read(ref waits), Interlocked.Read(ref healthHandlerFailures));
}
