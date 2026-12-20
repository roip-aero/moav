using System.Threading.Channels;
using Moav.Provider.Abstractions;

namespace Moav.Provider.SyntheticUavA;

/// <summary>
/// One simulation session (one lifecycle start). A one-shot timer from the injected <see cref="TimeProvider"/> is re-armed at
/// each absolute grid point <c>start + slot × period</c>. On each tick every entity samples once at the latest grid point
/// that has elapsed, so a late tick never produces a burst and source times never drift.
/// </summary>
/// <remarks>
/// Backpressure: a report is only generated when the bounded buffer has room for it. When the reader is slow, entities skip
/// sampling (counted as deferred) rather than producing reports that would have to be dropped, and the entity that waited
/// longest is served first when room returns. No generated report is ever discarded while the session runs.
/// </remarks>
internal sealed class ProductionSession : IDisposable
{
    private readonly TimeProvider time;
    private readonly DateTimeOffset start;
    private readonly TimeSpan period;
    private readonly int capacity;
    private readonly EntityGenerator[] generators;
    private readonly ProductionCounters counters;
    private readonly Action<ProductionSession> onFault;
    private readonly Channel<IncomingReport> reports;
    private readonly Lock sync = new();
    private ITimer? timer;
    private long nextSlot = 1;
    private bool stopped;
    private volatile bool abandoned;

    public ProductionSession(
        string id,
        TimeProvider time,
        TimeSpan period,
        int capacity,
        IEnumerable<EntityGenerator> generators,
        ProductionCounters counters,
        Action<ProductionSession> onFault)
    {
        this.onFault = onFault;
        Id = id;
        this.time = time;
        this.period = period;
        this.capacity = capacity;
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

    public void Start()
    {
        lock (sync)
        {
            timer = time.CreateTimer(static state => ((ProductionSession)state!).OnTick(), this, period, Timeout.InfiniteTimeSpan);
        }
    }

    /// <summary>Stops production. Reports already buffered stay readable; the reader completes after draining them.</summary>
    public void Stop()
    {
        ITimer? toDispose;
        lock (sync)
        {
            stopped = true;
            toDispose = timer;
            timer = null;
        }

        // Disposed outside the lock: timer implementations may hold their own lock while invoking OnTick.
        toDispose?.Dispose();
        reports.Writer.TryComplete();
    }

    /// <summary>Stops production and tells the reader to finish immediately, abandoning buffered reports.</summary>
    public void Abandon()
    {
        abandoned = true;
        Stop();
    }

    public void Dispose() => Abandon();

    private void OnTick()
    {
        try
        {
            Produce();
        }
        catch (Exception exception)
        {
            // A timer callback must not throw. Fault the session: the reader observes the exception after buffered reports.
            lock (sync)
            {
                stopped = true;
            }

            reports.Writer.TryComplete(exception);

            // Reported off the timer thread so the provider's lock is never taken inside a timer callback.
            ThreadPool.QueueUserWorkItem(static s => s.onFault(s), this, preferLocal: false);
        }
    }

    private void Produce()
    {
        lock (sync)
        {
            if (stopped)
            {
                return;
            }

            var now = time.GetUtcNow();
            var elapsedSlots = (now - start).Ticks / period.Ticks;
            if (elapsedSlots < nextSlot)
            {
                // Real timers may fire slightly early. Never stamp a slot that is not yet due (a source time in the
                // future); re-arm for the remaining time instead.
                timer?.Change(start + (period * nextSlot) - now, Timeout.InfiniteTimeSpan);
                return;
            }

            var slot = elapsedSlots;
            var sourceTimestamp = start + (period * slot);

            // Entities that waited longest go first, so sustained backpressure is shared fairly.
            foreach (var generator in generators.OrderBy(g => g.LastSlot))
            {
                if (reports.Reader.Count >= capacity)
                {
                    counters.Deferred();
                    continue;
                }

                // Only this method writes, under this lock, after checking room: the write cannot fail or wait.
                if (!reports.Writer.TryWrite(generator.Next(Id, slot, sourceTimestamp)))
                {
                    throw new InvalidOperationException("Report buffer rejected a report after reserving room.");
                }

                counters.Emitted();
            }

            nextSlot = slot + 1;
            var due = start + (period * nextSlot) - time.GetUtcNow();
            timer?.Change(due > TimeSpan.Zero ? due : TimeSpan.Zero, Timeout.InfiniteTimeSpan);
        }
    }
}

/// <summary>Thread-safe production counters shared by all sessions of a provider.</summary>
internal sealed class ProductionCounters
{
    private long emitted;
    private long deferred;

    public void Emitted() => Interlocked.Increment(ref emitted);

    public void Deferred() => Interlocked.Increment(ref deferred);

    public SyntheticUavAStatistics Snapshot() => new(Interlocked.Read(ref emitted), Interlocked.Read(ref deferred));
}
