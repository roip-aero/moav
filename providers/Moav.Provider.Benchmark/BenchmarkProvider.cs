using System.Globalization;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using Moav.Provider.Abstractions;

namespace Moav.Provider.Benchmark;

/// <summary>
/// The read-only synthetic benchmark source (<c>demo.benchmark</c>): the workload of a definition under
/// <c>synthetic/benchmark/</c>, produced on the injected clock.
/// </summary>
/// <remarks>
/// <para>Each start opens a new session and restarts the schedule. Report order, observation IDs and payloads repeat for
/// equal definitions; source time is the session start plus the time the report was due.</para>
/// <para>A full buffer makes production wait, so a slow reader never loses reports while the source runs. The wait is
/// reported by <see cref="GetStatistics"/>: offered follows the clock regardless of the reader. <see cref="ReadAsync"/>
/// supports one reader; it completes on stop after draining the buffer, and at once on release.</para>
/// </remarks>
public sealed class BenchmarkProvider : IMetadataProvider, IReportSource, IProviderLifecycle, IProviderHealth,
    ISyntheticSessions, IProviderDiagnostics
{
    private const int SessionHistory = 1024;

    private static readonly TimeSpan TimerTolerance = TimeSpan.FromMilliseconds(1);

    private readonly Lock gate = new();
    private readonly TimeProvider time;
    private readonly BenchmarkProfile profile;
    private readonly int bufferCapacity;
    private readonly BenchmarkWorkload workload;
    private readonly Dictionary<string, long> sessions = new(StringComparer.Ordinal);
    private readonly Queue<string> sessionOrder = new();
    private ProviderHealthSnapshot? pendingHealth;
    private long skippedHealthTransitions;
    private State state = State.Created;
    private BenchmarkRun? run;
    private TaskCompletionSource<BenchmarkRun?> nextRun = NewRunSignal();
    private long generation;
    private long finishedOffered;
    private long finishedDelayed;
    private long emitted;
    private long presentValues;
    private long absentValues;
    private bool publishingHealth;
    private volatile bool released;
    private int readerActive;
    private volatile ProviderHealthSnapshot current;

    /// <summary>Creates the provider.</summary>
    /// <param name="options">Settings, read once. Null uses defaults.</param>
    /// <param name="timeProvider">Clock and timers. Null uses <see cref="TimeProvider.System"/>.</param>
    /// <exception cref="ArgumentOutOfRangeException">An option is outside its accepted range.</exception>
    /// <exception cref="InvalidOperationException">The definition is not usable.</exception>
    public BenchmarkProvider(BenchmarkOptions? options = null, TimeProvider? timeProvider = null)
    {
        options ??= new BenchmarkOptions();
        ArgumentOutOfRangeException.ThrowIfLessThan(options.BufferCapacity, 1, nameof(options));
        ArgumentOutOfRangeException.ThrowIfGreaterThan(options.BufferCapacity, BenchmarkOptions.MaxBufferCapacity, nameof(options));
        if (!Enum.IsDefined(options.Profile))
        {
            throw new ArgumentOutOfRangeException(nameof(options), options.Profile, "Unknown profile.");
        }

        time = timeProvider ?? TimeProvider.System;
        profile = options.Profile;
        bufferCapacity = options.BufferCapacity;
        workload = BenchmarkWorkload.Load(options.DefinitionPath);
        current = Health(SourceConnectivity.Initializing, SourceActivity.Unavailable, null);
    }

    private enum State
    {
        Created,
        Initialized,
        Running,
        Stopped,
        Released,
    }

    /// <inheritdoc />
    public ProviderHealthSnapshot Current => current;

    /// <summary>Complete pending snapshots replaced while a health subscriber was busy.</summary>
    public long SkippedHealthTransitions => Interlocked.Read(ref skippedHealthTransitions);

    /// <inheritdoc />
    /// <remarks>Raised outside the provider's lock, in transition order. Subscriber exceptions are contained.</remarks>
    public event EventHandler<ProviderHealthSnapshot>? HealthChanged;

    /// <inheritdoc />
    public ValueTask<ProviderCatalog> LoadCatalogAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return ValueTask.FromResult(workload.Catalog);
    }

    /// <inheritdoc />
    public long? ConfirmedGeneration(string providerId, string sourceSessionId)
    {
        lock (gate)
        {
            return providerId == BenchmarkWorkload.ProviderId && sessions.TryGetValue(sourceSessionId, out var known)
                ? known
                : null;
        }
    }

    /// <summary>Offered, emitted and delayed reports, with the values present and absent in the emitted ones.</summary>
    public BenchmarkStatistics GetStatistics()
    {
        lock (gate)
        {
            return new(
                finishedOffered + (run?.Offered ?? 0),
                emitted,
                finishedDelayed + (run?.Delayed ?? 0),
                presentValues,
                absentValues);
        }
    }

    /// <inheritdoc />
    /// <remarks>Attempted is the offered count; nothing is suppressed, duplicated or malformed.</remarks>
    public IReadOnlyList<SyntheticCounts> GetCounts()
    {
        var statistics = GetStatistics();
        return [new(BenchmarkWorkload.ProviderId, statistics.Offered, 0, statistics.Emitted, 0, statistics.Delayed, 0)];
    }

    /// <inheritdoc />
    public Task InitializeAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        lock (gate)
        {
            ObjectDisposedException.ThrowIf(state == State.Released, this);
            if (state == State.Created)
            {
                state = State.Initialized;
                Transition(SourceConnectivity.Connected, SourceActivity.Unavailable, "initialized");
            }
        }

        PublishHealth();
        return Task.CompletedTask;
    }

    /// <inheritdoc />
    /// <exception cref="InvalidOperationException">The provider has not been initialized.</exception>
    public Task StartAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        BenchmarkRun started;
        lock (gate)
        {
            ObjectDisposedException.ThrowIf(state == State.Released, this);
            if (state == State.Created)
            {
                throw new InvalidOperationException("InitializeAsync must complete before StartAsync.");
            }

            if (state == State.Running)
            {
                return Task.CompletedTask;
            }

            started = new BenchmarkRun(time, workload, profile, bufferCapacity, OpenSession());
            run = started;
            state = State.Running;
            nextRun.TrySetResult(started);
            Transition(SourceConnectivity.Connected, SourceActivity.Active, "started");
        }

        // Runs up to its first wait, outside the lock.
        _ = ProduceAsync(started);
        PublishHealth();
        return Task.CompletedTask;
    }

    /// <inheritdoc />
    public Task StopAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        lock (gate)
        {
            if (state is not (State.Initialized or State.Running))
            {
                return Task.CompletedTask;
            }

            nextRun.TrySetResult(null);
            nextRun = NewRunSignal();
            EndRun(abandon: false);
            state = State.Stopped;
            Transition(SourceConnectivity.Stopped, SourceActivity.Unavailable, "stopped");
        }

        PublishHealth();
        return Task.CompletedTask;
    }

    /// <inheritdoc />
    /// <remarks>Entirely synchronous, so it completes even for a cancelled token. Buffered reports are abandoned.</remarks>
    public Task ReleaseAsync(CancellationToken cancellationToken)
    {
        lock (gate)
        {
            if (state == State.Released)
            {
                return Task.CompletedTask;
            }

            var wasStopped = state == State.Stopped;
            state = State.Released;
            released = true;
            EndRun(abandon: true);
            nextRun.TrySetResult(null);
            if (!wasStopped)
            {
                Transition(SourceConnectivity.Stopped, SourceActivity.Unavailable, "released");
            }
        }

        PublishHealth();
        return Task.CompletedTask;
    }

    /// <inheritdoc />
    public ValueTask DisposeAsync() => new(ReleaseAsync(CancellationToken.None));

    /// <inheritdoc />
    /// <exception cref="InvalidOperationException">Another enumeration is already active.</exception>
    public async IAsyncEnumerable<IncomingReport> ReadAsync([EnumeratorCancellation] CancellationToken cancellationToken)
    {
        if (Interlocked.CompareExchange(ref readerActive, 1, 0) != 0)
        {
            throw new InvalidOperationException("The benchmark report source supports a single reader.");
        }

        try
        {
            Task<BenchmarkRun?> attaching;
            lock (gate)
            {
                attaching = state switch
                {
                    State.Released => Task.FromResult<BenchmarkRun?>(null),
                    State.Running => Task.FromResult(run),
                    _ => nextRun.Task,
                };
            }

            if (await attaching.WaitAsync(cancellationToken) is not { } attached)
            {
                yield break;
            }

            var reader = attached.Buffer.Reader;
            while (await reader.WaitToReadAsync(cancellationToken))
            {
                while (!released && !attached.Abandoned && reader.TryRead(out var produced))
                {
                    lock (gate)
                    {
                        emitted++;
                        presentValues += produced.Present;
                        absentValues += produced.Absent;
                    }

                    yield return produced.Report;
                    cancellationToken.ThrowIfCancellationRequested();
                }

                if (released || attached.Abandoned)
                {
                    yield break;
                }
            }
        }
        finally
        {
            Volatile.Write(ref readerActive, 0);
        }
    }

    private static TaskCompletionSource<BenchmarkRun?> NewRunSignal() =>
        new(TaskCreationOptions.RunContinuationsAsynchronously);

    // Called under the gate.
    private string OpenSession()
    {
        var id = string.Create(
            CultureInfo.InvariantCulture,
            $"run-{time.GetUtcNow().UtcDateTime:yyyyMMdd'T'HHmmssfff'Z'}-{RandomNumberGenerator.GetHexString(8, lowercase: true)}");
        sessions.Add(id, ++generation);
        sessionOrder.Enqueue(id);
        if (sessionOrder.Count > SessionHistory)
        {
            sessions.Remove(sessionOrder.Dequeue());
        }

        return id;
    }

    // Called under the gate.
    private void EndRun(bool abandon)
    {
        if (run is { } ending)
        {
            run = null;
            finishedOffered += ending.Offered;
            finishedDelayed += ending.Delayed;
            ending.Stop(abandon);
        }
    }

    private async Task ProduceAsync(BenchmarkRun producing)
    {
        var stop = producing.Stopping;
        try
        {
            for (long index = 0; ; index++)
            {
                var due = producing.Due(index);
                await WaitUntilAsync(producing, due, stop).ConfigureAwait(false);
                var produced = producing.Build(index);
                while (true)
                {
                    lock (gate)
                    {
                        if (!ReferenceEquals(run, producing))
                        {
                            return;
                        }

                        if (producing.TryWrite(produced, due))
                        {
                            break;
                        }
                    }

                    if (!await producing.Buffer.Writer.WaitToWriteAsync(stop).ConfigureAwait(false))
                    {
                        return;
                    }

                    lock (gate)
                    {
                        producing.Unblock();
                    }
                }
            }
        }
        catch (Exception) when (stop.IsCancellationRequested)
        {
            // Stopped while waiting for a due time or for buffer room.
        }
#pragma warning disable CA1031 // A production fault must reach the reader and health, not crash the host.
        catch (Exception exception)
#pragma warning restore CA1031
        {
            lock (gate)
            {
                if (!ReferenceEquals(run, producing))
                {
                    return;
                }

                // The reader observes the fault after the buffered reports.
                producing.Buffer.Writer.TryComplete(exception);
                EndRun(abandon: false);
                nextRun = NewRunSignal();
                state = State.Stopped;
                Transition(SourceConnectivity.Faulted, SourceActivity.Unavailable, "generator-fault");
            }

            PublishHealth();
        }
    }

    private async ValueTask WaitUntilAsync(BenchmarkRun producing, TimeSpan due, CancellationToken stop)
    {
        while (true)
        {
            stop.ThrowIfCancellationRequested();
            var reading = time.GetTimestamp();
            var remaining = due - producing.Elapsed;
            if (remaining <= TimeSpan.Zero)
            {
                return;
            }

            // Whole milliseconds, rounded up: shorter timers would fire at once and spin.
            using var timer = CancellationTokenSource.CreateLinkedTokenSource(stop);
            var delay = Task.Delay(TimeSpan.FromMilliseconds(Math.Ceiling(remaining.TotalMilliseconds)), time, timer.Token);

            // A clock that moved while the timer was armed would make it late by that movement: measure again.
            if (time.GetElapsedTime(reading) <= TimerTolerance)
            {
                await delay.ConfigureAwait(false);
            }

            await timer.CancelAsync().ConfigureAwait(false);
        }
    }

    // Called under the gate.
    private void Transition(SourceConnectivity connectivity, SourceActivity activity, string reasonCode)
    {
        current = Health(connectivity, activity, reasonCode);
        if (pendingHealth is not null)
        {
            Interlocked.Increment(ref skippedHealthTransitions);
        }

        pendingHealth = current;
    }

    private ProviderHealthSnapshot Health(SourceConnectivity connectivity, SourceActivity activity, string? reasonCode) =>
        new([new SourceHealth(BenchmarkWorkload.ProviderId, connectivity, activity, reasonCode, time.GetUtcNow())]);

    // Delivers queued transitions outside the gate, one publisher at a time, so handlers see them in order and may call back.
    private void PublishHealth()
    {
        lock (gate)
        {
            if (publishingHealth)
            {
                return;
            }

            publishingHealth = true;
        }

        while (true)
        {
            ProviderHealthSnapshot? next;
            lock (gate)
            {
                next = pendingHealth;
                pendingHealth = null;
                if (next is null)
                {
                    publishingHealth = false;
                    return;
                }
            }

            foreach (var handler in HealthChanged?.GetInvocationList() ?? [])
            {
                try
                {
                    ((EventHandler<ProviderHealthSnapshot>)handler)(this, next);
                }
#pragma warning disable CA1031 // One subscriber must not stop the others or fault the producer.
                catch (Exception)
#pragma warning restore CA1031
                {
                }
            }
        }
    }
}
