using System.Globalization;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using Moav.Contracts.Errors;
using Moav.Contracts.Requests;
using Moav.Provider.Abstractions;
using Moav.Simulation.Control;
using Moav.Simulation.Generators;

namespace Moav.Provider.SyntheticUavA;

/// <summary>
/// Deterministic synthetic source A. Publishes the configured <c>a.overview</c> fixture catalog and, while started, produces one
/// schema-valid report per entity and period from seeded per-entity generators driven by the injected <see cref="TimeProvider"/>.
/// Every slot is produced, in slot order and catalog entity order; a slow reader delays production (source time then lags the
/// clock) but never causes a slot to be skipped, so the report sequence does not depend on reader timing.
/// </summary>
/// <remarks>
/// <para>Lifecycle: <see cref="InitializeAsync"/> once, then any number of <see cref="StartAsync"/>/<see cref="StopAsync"/>
/// cycles, then <see cref="ReleaseAsync"/> (or <see cref="DisposeAsync"/>). Every start opens a new source session whose
/// generators restart from the seed; observation IDs (<c>&lt;entityId&gt;-&lt;n&gt;</c>) are unique per session. All operations
/// are synchronous and complete immediately, so no graceful work can be cut short by cancellation.</para>
/// <para>Session identity is separate from the deterministic content: the source session ID
/// <c>run-&lt;yyyyMMddTHHmmssfffZ&gt;-&lt;8 hex&gt;</c> combines the start time from the injected <see cref="TimeProvider"/> with a
/// cryptographically random suffix, so it differs across starts, provider instances and process restarts, while observation
/// IDs, source timestamps and payloads depend only on the seed and the slot.</para>
/// <para><see cref="HealthChanged"/> is raised after the transition is complete, outside the provider's lock, in transition
/// order. A handler may call lifecycle methods; transitions it causes are delivered after it returns, never nested. Each
/// subscriber is called separately and its exceptions are contained (counted in
/// <see cref="SyntheticUavAStatistics.HealthHandlerFailures"/>, latest kept in <see cref="LastHealthHandlerFailure"/>), so a
/// throwing subscriber can neither stop later subscribers nor escape to a lifecycle caller or a thread-pool callback; the
/// recorded <see cref="Current"/> health is unaffected.</para>
/// <para><see cref="ReadAsync"/> supports a single reader. It attaches to the running session (waiting for the next start if
/// none runs), yields its reports in production order and completes when that session stops (after draining reports already
/// buffered). Release ends it immediately, without yielding further reports, whether its session is running or stopped and
/// still being drained.</para>
/// <para>With <see cref="SyntheticUavADataset.Simulation"/> the provider instead runs the declarative dataset
/// <c>synthetic/demo.uav-a/</c> on the simulation engine: one entity, controlled by the <c>a.sim.*</c> operations. A reset
/// or restart opens a new source session of the next generation.</para>
/// </remarks>
public sealed class SyntheticUavAProvider : IMetadataProvider, IReportSource, IProviderLifecycle, IProviderHealth, IOperationExecutor,
    ISyntheticSessions, IProviderDiagnostics
{
    private const int SessionHistory = 1024;
    private const int HealthBacklog = 8;
    private readonly TimeProvider time;
    private readonly TimeProvider retryClock;
    private readonly int seed;
    private readonly TimeSpan period;
    private readonly int bufferCapacity;
    private readonly EmbeddedCatalog catalog;
    private readonly ProductionCounters counters = new();
    private readonly Lock gate = new();
    // A queue, not only the newest state: a fault is published later than it is committed, so an immediate restart must
    // not replace it.
    private readonly Queue<ProviderHealthSnapshot> healthOutbox = new();
    private long skippedHealthTransitions;
    private readonly DatasetDefinition? definition;
    private readonly TimeSpan? periodOverride;
    private readonly Dictionary<string, long> fixtureSessions = new(StringComparer.Ordinal);
    private readonly Queue<string> fixtureSessionOrder = new();
    private long fixtureGeneration;
    private volatile SimulationCore? simulation;
    private State state = State.Created;
    private IProductionSession? session;
    private TaskCompletionSource<IProductionSession?> nextSession = NewSessionSignal();
    private bool publishingHealth;
    private volatile bool released;
    private int readerActive;
    private volatile ProviderHealthSnapshot current;

    /// <summary>Creates the provider. Both arguments are optional so it can be constructed without dependency injection.</summary>
    /// <param name="options">Settings, read once. Null uses defaults.</param>
    /// <param name="timeProvider">Clock and timers. Null uses <see cref="TimeProvider.System"/>.</param>
    /// <exception cref="ArgumentOutOfRangeException">An option is outside its accepted range.</exception>
    public SyntheticUavAProvider(SyntheticUavAOptions? options = null, TimeProvider? timeProvider = null)
        : this(options, timeProvider, TimeProvider.System)
    {
    }

    // Registration retries need an independent clock because the source clock can stop at the deadline.
    internal SyntheticUavAProvider(SyntheticUavAOptions? options, TimeProvider? timeProvider, TimeProvider retryClock)
    {
        this.retryClock = retryClock;
        options ??= new SyntheticUavAOptions();
        if (options.IntervalMs is { } intervalMs)
        {
            ArgumentOutOfRangeException.ThrowIfLessThan(intervalMs, 1, nameof(options));
            ArgumentOutOfRangeException.ThrowIfGreaterThan(intervalMs, SyntheticUavAOptions.MaxIntervalMs, nameof(options));
        }

        ArgumentOutOfRangeException.ThrowIfLessThan(options.BufferCapacity, 1, nameof(options));
        ArgumentOutOfRangeException.ThrowIfGreaterThan(options.BufferCapacity, SyntheticUavAOptions.MaxBufferCapacity, nameof(options));

        time = timeProvider ?? TimeProvider.System;
        if (!Enum.IsDefined(options.Dataset))
        {
            throw new ArgumentOutOfRangeException(nameof(options), options.Dataset, "Unknown dataset.");
        }

        catalog = EmbeddedCatalog.FromPath(options.CatalogPath, options.Dataset);
        seed = options.Seed;
        bufferCapacity = options.BufferCapacity;
        periodOverride = options.IntervalMs is { } interval ? TimeSpan.FromMilliseconds(interval) : null;
        if (options.Dataset == SyntheticUavADataset.Simulation)
        {
            definition = SimulationDataset.Definition;
            catalog.EnsureDescribes(definition);
            period = periodOverride ?? definition.Entities[0].Reports[0].Period;
        }
        else
        {
            period = periodOverride ?? TimeSpan.FromMilliseconds(catalog.Report.ExpectedIntervalMs ?? 1000);
        }

        current = Health(SourceConnectivity.Initializing, SourceActivity.Unavailable, reasonCode: null);
    }

    private enum State
    {
        Created,
        Initialized,
        Running,
        Stopped,
        Released,
    }

    /// <summary>Originating source providerId of this provider.</summary>
    public string ProviderId => catalog.Source.ProviderId;

    /// <summary>Production period: the option override, else the catalog <c>expectedIntervalMs</c> or the dataset period.</summary>
    public TimeSpan Period => period;

    /// <summary>
    /// Source session ID of the running session, or null when not running. Unique per start:
    /// <c>run-&lt;yyyyMMddTHHmmssfffZ&gt;-&lt;8 hex&gt;</c> (start time from the <see cref="TimeProvider"/> plus a random suffix).
    /// </summary>
    public string? CurrentSessionId
    {
        get
        {
            lock (gate)
            {
                return session?.Id;
            }
        }
    }

    /// <summary>Production and diagnostic counters across all sessions.</summary>
    public SyntheticUavAStatistics Statistics => counters.Snapshot();

    /// <summary>The latest exception thrown by a <see cref="HealthChanged"/> subscriber (contained, not rethrown), or null.</summary>
    public Exception? LastHealthHandlerFailure => counters.LastHealthHandlerFailure;

    /// <inheritdoc />
    public ProviderHealthSnapshot Current => current;

    /// <summary>Oldest pending health snapshots discarded because a busy subscriber let the backlog fill.</summary>
    public long SkippedHealthTransitions => Interlocked.Read(ref skippedHealthTransitions);

    public IReadOnlyList<ReplaySession> ReplaySessions => simulation?.Replay.Snapshot() ?? [];

    /// <inheritdoc />
    /// <remarks>Simulation mode counts resets and restarts, fixture mode counts starts. The latest 1024 are remembered.</remarks>
    public long? ConfirmedGeneration(string providerId, string sourceSessionId)
    {
        ArgumentNullException.ThrowIfNull(sourceSessionId);
        if (providerId != ProviderId)
        {
            return null;
        }

        if (definition is not null)
        {
            return simulation?.Controller.GenerationOf(sourceSessionId);
        }

        lock (gate)
        {
            return fixtureSessions.TryGetValue(sourceSessionId, out var generation) ? generation : null;
        }
    }

    /// <inheritdoc />
    /// <remarks>Empty in fixture mode, which injects no anomalies and so has no synthetic counters.</remarks>
    public IReadOnlyList<SyntheticCounts> GetCounts()
    {
        if (definition is null)
        {
            return [];
        }

        var counts = simulation?.Controller.Statistics.Anomalies;
        return
        [
            new SyntheticCounts(ProviderId, counts?.Attempted ?? 0, counts?.Suppressed ?? 0, counts?.Emitted ?? 0,
                counts?.Duplicate ?? 0, counts?.Delayed ?? 0, counts?.Malformed ?? 0),
        ];
    }

    /// <inheritdoc />
    /// <remarks>
    /// Raised outside the provider's lock once the transition is complete, in transition order and never nested. Handlers may
    /// call lifecycle methods. Each subscriber is called separately; an exception it throws is contained and counted, and the
    /// remaining subscribers still receive the transition.
    /// </remarks>
    public event EventHandler<ProviderHealthSnapshot>? HealthChanged;

    /// <inheritdoc />
    public ValueTask<ProviderCatalog> LoadCatalogAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return ValueTask.FromResult(catalog.Catalog);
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
    /// <exception cref="ObjectDisposedException">The provider has been released.</exception>
    /// <remarks>
    /// The session is created and published under the provider's lock; its production loop is started only after the lock is
    /// released, so production never runs while the lock is held.
    /// </remarks>
    public Task StartAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        IProductionSession started;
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

            started = definition is null ? NewFixtureSession() : NewSimulationSession(definition);
            session = started;
            state = State.Running;

            // Resolve readers waiting for this start before anything else can observe the new state.
            nextSession.TrySetResult(started);
            var (connectivity, activity, reason) = RunningHealth();
            Transition(connectivity, activity, simulation is null ? "started" : reason);
        }

        // A stop or release in the meantime has already cancelled the session; its loop then ends at once.
        var startup = started.Start();
        PublishHealth();
        return startup;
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

            // Detached before stopping, so nothing the stop runs inline can be mistaken for the current session.
            nextSession.TrySetResult(null);
            var stopping = session;
            session = null;
            nextSession = NewSessionSignal();
            state = State.Stopped;
            stopping?.Stop();
            Transition(SourceConnectivity.Stopped, SourceActivity.Unavailable, "stopped");
        }

        PublishHealth();
        return Task.CompletedTask;
    }

    /// <inheritdoc />
    /// <remarks>
    /// Release is entirely synchronous (cancel production, complete the buffer, wake the reader), so it always completes and
    /// never throws <see cref="OperationCanceledException"/>, even for an already cancelled token. Reports still buffered are
    /// abandoned, including those of a stopped session the reader is still draining: the reader completes without yielding
    /// them.
    /// </remarks>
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

            // Provider-wide signal: the reader may be draining a stopped session this provider no longer references.
            released = true;
            var abandoning = session;
            session = null;
            abandoning?.Abandon();
            nextSession.TrySetResult(null);
            if (!wasStopped)
            {
                Transition(SourceConnectivity.Stopped, SourceActivity.Unavailable, "released");
            }
        }

        PublishHealth();
        return Task.CompletedTask;
    }

    /// <summary>Idempotent fallback equivalent to <c>ReleaseAsync(CancellationToken.None)</c>.</summary>
    public ValueTask DisposeAsync() => new(ReleaseAsync(CancellationToken.None));

    /// <inheritdoc />
    /// <exception cref="InvalidOperationException">Another enumeration is already active (single reader).</exception>
    public async IAsyncEnumerable<IncomingReport> ReadAsync([EnumeratorCancellation] CancellationToken cancellationToken)
    {
        if (Interlocked.CompareExchange(ref readerActive, 1, 0) != 0)
        {
            throw new InvalidOperationException("The synthetic UAV A report source supports a single reader.");
        }

        try
        {
            var attached = await WaitForSessionAsync().WaitAsync(cancellationToken);
            if (attached is null)
            {
                yield break;
            }

            // A stopped session's buffer is already complete, so WaitToReadAsync never waits for it: checking the release
            // signal between reports is enough to abandon a session that is being drained.
            var reader = attached.Reports;
            while (await reader.WaitToReadAsync(cancellationToken))
            {
                while (!IsAbandoned(attached) && reader.TryRead(out var report))
                {
                    yield return report;
                    cancellationToken.ThrowIfCancellationRequested();
                }

                if (IsAbandoned(attached))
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

    /// <inheritdoc />
    /// <remarks>
    /// Executes only allowlisted operations that the loaded catalog declares; the default fixture catalog declares none.
    /// Executions are independent of report production, so <c>a.sim.*</c> controls also run while paused or interrupted.
    /// <c>a.run-steps</c> delays use the provider's <see cref="TimeProvider"/>.
    /// </remarks>
    /// <exception cref="ObjectDisposedException">The provider has been released.</exception>
    public Task<OperationResult> ExecuteAsync(
        OperationInvocation invocation, IProgress<RequestProgress> progress, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(invocation);
        ArgumentNullException.ThrowIfNull(progress);
        ObjectDisposedException.ThrowIf(released, this);
        cancellationToken.ThrowIfCancellationRequested();
        var declared = invocation.ProviderId == ProviderId && catalog.Catalog.Operations?.Any(o =>
            o.Id == invocation.OperationId && o.Version == invocation.OperationVersion) == true;
        if (!declared)
        {
            return Task.FromResult(OperationResult.Failure(ErrorCodes.UnknownOperation, "The operation is not offered by this provider."));
        }

        return invocation.OperationId.StartsWith(SimulationOperations.Prefix, StringComparison.Ordinal)
            ? Task.FromResult(Control(invocation))
            : SyntheticOperations.ExecuteAsync(invocation, seed, time, progress, cancellationToken);
    }

    private OperationResult Control(OperationInvocation invocation)
    {
        if (simulation is not { } core)
        {
            return OperationResult.Failure(ErrorCodes.ProviderFailure, "The simulation has not been started.");
        }

        OperationResult result;
        lock (gate)
        {
            // Serialize the applied control and its health transition.
            result = SimulationOperations.Execute(invocation.OperationId, invocation.Input, core);
            if (state == State.Running)
            {
                var (connectivity, activity, reason) = RunningHealth();
                var source = current.Sources[0];
                if (source.Connectivity != connectivity || source.Activity != activity || source.ReasonCode != reason)
                {
                    Transition(connectivity, activity, reason);
                }
            }
        }

        PublishHealth();
        return result;
    }

    // Interruption outranks pause, and an intentional pause outranks silence.
    private (SourceConnectivity, SourceActivity, string) RunningHealth()
    {
        var control = simulation?.Controller.State;
        var (connectivity, activity, reason) = control switch
        {
            { Scenario: SimulationCore.InterruptedScenario } =>
                (SourceConnectivity.Reconnecting, SourceActivity.Unavailable, "interrupted"),
            { Paused: true } => (SourceConnectivity.Connected, SourceActivity.Paused, "paused"),
            { Scenario: SimulationCore.SilentScenario } => (SourceConnectivity.Connected, SourceActivity.Silent, "silent"),
            _ => (SourceConnectivity.Connected, SourceActivity.Active, "producing"),
        };
        return (connectivity, activity, control is null ? reason : $"{reason}-{control.Scenario}");
    }

    // Both session factories run under the gate.
    private ProductionSession NewFixtureSession()
    {
        var id = NewSessionId(time.GetUtcNow());
        fixtureSessions.Add(id, ++fixtureGeneration);
        fixtureSessionOrder.Enqueue(id);
        if (fixtureSessionOrder.Count > SessionHistory)
        {
            fixtureSessions.Remove(fixtureSessionOrder.Dequeue());
        }

        var generators = catalog.Entities.Select(entity =>
            new EntityGenerator(seed, ProviderId, entity.Id, catalog.Report.Id, catalog.Report.SchemaVersion));
        return new ProductionSession(
            id, time, retryClock, period, bufferCapacity, generators, counters, CommitSessionFault, OnSessionFaultNotified);
    }

    private SimulationSession NewSimulationSession(DatasetDefinition dataset)
    {
        if (simulation is { } core)
        {
            core.Restart(time.GetUtcNow());
        }
        else
        {
            simulation = core = new SimulationCore(dataset, seed, periodOverride, time, () => NewSessionId(time.GetUtcNow()));
        }

        return new SimulationSession(core, bufferCapacity, counters, CommitSessionFault, OnSessionFaultNotified);
    }

    private static TaskCompletionSource<IProductionSession?> NewSessionSignal() =>
        new(TaskCreationOptions.RunContinuationsAsynchronously);

    // Start time (for readability and ordering in diagnostics) plus 32 random bits, so sessions of different provider
    // instances or processes started at the same instant still differ. Never derived from the seed.
    private static string NewSessionId(DateTimeOffset startedAt) => string.Create(
        CultureInfo.InvariantCulture,
        $"run-{startedAt.UtcDateTime:yyyyMMdd'T'HHmmssfff'Z'}-{RandomNumberGenerator.GetHexString(8, lowercase: true)}");

    private bool IsAbandoned(IProductionSession attached) => released || attached.Abandoned;

    private Task<IProductionSession?> WaitForSessionAsync()
    {
        lock (gate)
        {
            return state switch
            {
                State.Released => Task.FromResult<IProductionSession?>(null),
                State.Running => Task.FromResult(session),
                _ => nextSession.Task,
            };
        }
    }

    // Called by the production loop of a faulting session before it exposes the exception to the reader, so a reader that
    // observes the fault and restarts at once finds the provider stopped. Only the current session can be committed: a
    // fault of a session that was already stopped, released or replaced never touches the provider. Idempotent.
    private void CommitSessionFault(IProductionSession faulted)
    {
        lock (gate)
        {
            if (!ReferenceEquals(session, faulted))
            {
                return;
            }

            session = null;
            nextSession = NewSessionSignal();
            state = State.Stopped;
            Transition(SourceConnectivity.Faulted, SourceActivity.Unavailable, "generator-fault");
        }
    }

    // Called on the thread pool after the fault was exposed: publishes the queued health outside the lock. Commits again in
    // case the synchronous commit failed (a no-op otherwise, and for a session that is no longer current).
    private void OnSessionFaultNotified(IProductionSession faulted)
    {
        CommitSessionFault(faulted);
        PublishHealth();
    }

    // Called under the gate, after the state change it describes: records the snapshot and queues it for PublishHealth.
    private void Transition(SourceConnectivity connectivity, SourceActivity activity, string reasonCode)
    {
        var snapshot = Health(connectivity, activity, reasonCode);
        current = snapshot;
        if (healthOutbox.Count == HealthBacklog)
        {
            healthOutbox.Dequeue();
            Interlocked.Increment(ref skippedHealthTransitions);
        }

        healthOutbox.Enqueue(snapshot);
    }

    // Delivers queued transitions outside the gate, one at a time and in order. A handler that calls a lifecycle method
    // (reentrancy) or a concurrent caller only queues its transitions; the thread already publishing delivers them after the
    // current handler returns, so handlers never run nested and never see the provider mid-transition. Handlers must not
    // block (IProviderHealth contract). Subscriber exceptions never propagate (see NotifyHealthSubscribers): this also runs on
    // the thread pool for a production fault, where an escaping exception would terminate the host process.
    private void PublishHealth()
    {
        while (true)
        {
            ProviderHealthSnapshot next;
            lock (gate)
            {
                if (publishingHealth || healthOutbox.Count == 0)
                {
                    return;
                }

                publishingHealth = true;
                next = healthOutbox.Dequeue();
            }

            try
            {
                NotifyHealthSubscribers(next);
            }
            finally
            {
                lock (gate)
                {
                    publishingHealth = false;
                }
            }
        }
    }

    // Calls each subscriber separately so one that throws cannot stop the others; its exception is contained and recorded.
    private void NotifyHealthSubscribers(ProviderHealthSnapshot snapshot)
    {
        if (HealthChanged is not { } handlers)
        {
            return;
        }

        foreach (var handler in handlers.GetInvocationList())
        {
            try
            {
                ((EventHandler<ProviderHealthSnapshot>)handler)(this, snapshot);
            }
            catch (Exception exception)
            {
                counters.HealthHandlerFailed(exception);
            }
        }
    }

    private ProviderHealthSnapshot Health(SourceConnectivity connectivity, SourceActivity activity, string? reasonCode) =>
        new([new SourceHealth(catalog.Source.ProviderId, connectivity, activity, reasonCode, time.GetUtcNow())]);
}
