using System.Globalization;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text.Json;
using Moav.Contracts.Errors;
using Moav.Contracts.Requests;
using Moav.Contracts.Serialization;
using Moav.Provider.Abstractions;
using Moav.Simulation.Anomalies;
using Moav.Simulation.Control;

namespace Moav.Provider.SyntheticUavB;

/// <summary>
/// Synthetic source B (<c>demo.uav-b</c>): a programmatic catalog, a C# event generator for <c>b.inspection</c> and the
/// <c>b.sim.*</c> controls over the shared scheduling and anomaly primitives.
/// </summary>
/// <remarks>
/// <para>Each start opens a new session in the normal scenario, running at speed 1. A reset opens a new session inside the
/// running stream and keeps pause, speed and scenario. Session generations increase across both. Events, observation IDs
/// and payloads repeat for equal seed and ordered inputs; source time is the session start plus logical time.</para>
/// <para>A full buffer makes production wait, so a slow reader never loses reports. Only buffered reports count as
/// emitted. Stopping suppresses any remaining unbuffered occurrences. <see cref="ReadAsync"/> supports one reader; it
/// completes on stop after draining the buffer, and at once on release.</para>
/// </remarks>
public sealed class SyntheticUavBProvider : IMetadataProvider, IReportSource, IProviderLifecycle, IProviderHealth,
    IOperationExecutor, ISyntheticSessions, IProviderDiagnostics
{
    private const int SessionHistory = 1024;

    private readonly Lock gate = new();
    private readonly TimeProvider time;
    private readonly int seed;
    private readonly int bufferCapacity;
    private readonly ProviderCatalog catalog;
    private readonly string[] entities;
    private readonly int schemaVersion;
    private readonly IReadOnlyDictionary<string, AnomalyPlan> scenarios;
    private readonly Dictionary<string, long> sessions = new(StringComparer.Ordinal);
    private readonly Queue<string> sessionOrder = new();
    private ProviderHealthSnapshot? pendingHealth;
    private long skippedHealthTransitions;
    private State state = State.Created;
    private ReplayJournal? replay;
    private InspectionRun? run;
    private TaskCompletionSource<InspectionRun?> nextRun = NewRunSignal();
    private SyntheticCounts finished;
    private long generation;
    private long resets;
    private bool publishingHealth;
    private volatile bool released;
    private int readerActive;
    private volatile ProviderHealthSnapshot current;

    /// <summary>Creates the provider.</summary>
    /// <param name="options">Settings, read once. Null uses defaults.</param>
    /// <param name="timeProvider">Clock and timers. Null uses <see cref="TimeProvider.System"/>.</param>
    /// <exception cref="ArgumentOutOfRangeException">An option is outside its accepted range.</exception>
    /// <exception cref="InvalidOperationException">The catalog file is not usable.</exception>
    public SyntheticUavBProvider(SyntheticUavBOptions? options = null, TimeProvider? timeProvider = null)
    {
        options ??= new SyntheticUavBOptions();
        if (options.IntervalMs is { } interval)
        {
            ArgumentOutOfRangeException.ThrowIfLessThan(interval, 1, nameof(options));
            ArgumentOutOfRangeException.ThrowIfGreaterThan(interval, SyntheticUavBOptions.MaxIntervalMs, nameof(options));
        }

        ArgumentOutOfRangeException.ThrowIfLessThan(options.BufferCapacity, 1, nameof(options));
        ArgumentOutOfRangeException.ThrowIfGreaterThan(options.BufferCapacity, SyntheticUavBOptions.MaxBufferCapacity, nameof(options));

        time = timeProvider ?? TimeProvider.System;
        seed = options.Seed;
        bufferCapacity = options.BufferCapacity;
        catalog = options.CatalogPath is { } path ? InspectionCatalog.Load(path) : InspectionCatalog.Build();
        var report = catalog.Reports.Single(r => r.Id == InspectionCatalog.ReportId);
        schemaVersion = report.SchemaVersion;
        entities = [.. catalog.Entities.Where(e => e.ProviderId == InspectionCatalog.ProviderId).Select(e => e.Id)];
        Period = TimeSpan.FromMilliseconds(options.IntervalMs ?? report.ExpectedIntervalMs ?? 1000);
        scenarios = InspectionScenarios.Create(Period);
        finished = new SyntheticCounts(InspectionCatalog.ProviderId, 0, 0, 0, 0, 0, 0);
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

    /// <summary>Originating source providerId.</summary>
    public string ProviderId => catalog.Sources[0].ProviderId;

    /// <summary>Logical time between events of one entity.</summary>
    public TimeSpan Period { get; }

    /// <inheritdoc />
    public ProviderHealthSnapshot Current => current;

    /// <summary>Complete pending snapshots replaced while a health subscriber was busy.</summary>
    public long SkippedHealthTransitions => Interlocked.Read(ref skippedHealthTransitions);

    public IReadOnlyList<ReplaySession> ReplaySessions
    {
        get
        {
            lock (gate)
            {
                return replay?.Snapshot() ?? [];
            }
        }
    }

    /// <inheritdoc />
    /// <remarks>Raised outside the provider's lock, in transition order. Subscriber exceptions are contained.</remarks>
    public event EventHandler<ProviderHealthSnapshot>? HealthChanged;

    /// <inheritdoc />
    public ValueTask<ProviderCatalog> LoadCatalogAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return ValueTask.FromResult(catalog);
    }

    /// <inheritdoc />
    public long? ConfirmedGeneration(string providerId, string sourceSessionId)
    {
        lock (gate)
        {
            return providerId == ProviderId && sessions.TryGetValue(sourceSessionId, out var known) ? known : null;
        }
    }

    /// <inheritdoc />
    public IReadOnlyList<SyntheticCounts> GetCounts()
    {
        lock (gate)
        {
            return [run is null ? finished : Add(finished, run.Statistics)];
        }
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
        InspectionRun started;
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

            replay ??= new ReplayJournal(ProviderId, catalog.Sources[0].Revision, "b-scenarios-r1", seed, Period);
            started = new InspectionRun(
                time, Period, bufferCapacity, seed, entities, schemaVersion, scenarios, _ => OpenSession(), replay);
            run = started;
            state = State.Running;
            nextRun.TrySetResult(started);
            Transition(SourceConnectivity.Connected, SourceActivity.Active, "active-normal");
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
            throw new InvalidOperationException("The synthetic UAV B report source supports a single reader.");
        }

        try
        {
            Task<InspectionRun?> attaching;
            lock (gate)
            {
                attaching = state switch
                {
                    State.Released => Task.FromResult<InspectionRun?>(null),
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
                while (!released && !attached.Abandoned && reader.TryRead(out var report))
                {
                    yield return report;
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

    /// <inheritdoc />
    /// <remarks>
    /// Controls complete at once, also while production is paused or interrupted. They need a running source; sample and
    /// statistics do not.
    /// </remarks>
    public Task<OperationResult> ExecuteAsync(
        OperationInvocation invocation, IProgress<RequestProgress> progress, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(invocation);
        ArgumentNullException.ThrowIfNull(progress);
        ObjectDisposedException.ThrowIf(released, this);
        cancellationToken.ThrowIfCancellationRequested();
        if (invocation.ProviderId != ProviderId || catalog.Operations?.Any(o =>
            o.Id == invocation.OperationId && o.Version == invocation.OperationVersion) != true)
        {
            return Failed(ErrorCodes.UnknownOperation, "The operation is not offered by this provider.");
        }

        if (invocation.EntityId is not null)
        {
            return Failed(ErrorCodes.TargetInvalid, "The operation does not address an entity.");
        }

        OperationResult result;
        lock (gate)
        {
            result = invocation.OperationId switch
            {
                SimulationOperations.Sample => Sample(invocation.Input),
                SimulationOperations.Statistics => Statistics(invocation.Input),
                _ => Control(invocation.OperationId, invocation.Input),
            };
        }

        PublishHealth();
        return Task.FromResult(result);
    }

    private static Task<OperationResult> Failed(string code, string message) =>
        Task.FromResult(OperationResult.Failure(code, message));

    private static OperationResult InvalidInput() =>
        OperationResult.Failure(ErrorCodes.InputSchemaInvalid, "The input is not supported by the operation.");

    private static OperationResult Success<T>(T output) =>
        OperationResult.Success(JsonSerializer.SerializeToElement(output, MoavJson.Options));

    private static TaskCompletionSource<InspectionRun?> NewRunSignal() =>
        new(TaskCreationOptions.RunContinuationsAsynchronously);

    private static SyntheticCounts Add(SyntheticCounts total, AnomalyStatistics run) => new(
        total.ProviderId,
        total.Attempted + run.Attempted,
        total.Suppressed + run.Suppressed,
        total.Emitted + run.Emitted,
        total.Duplicate + run.Duplicate,
        total.Delayed + run.Delayed,
        total.Malformed + run.Malformed);

    // Called under the gate, once for every new generation.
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
            finished = Add(finished, ending.Stop(abandon));
        }
    }

    private async Task ProduceAsync(InspectionRun producing)
    {
        var stop = producing.Stopping;
        try
        {
            while (true)
            {
                var scheduled = await producing.Scheduler.NextAsync(stop).ConfigureAwait(false);
                IReadOnlyList<IncomingReport> batch;
                lock (gate)
                {
                    if (!ReferenceEquals(run, producing))
                    {
                        return;
                    }

                    batch = producing.Produce(scheduled);
                }

                foreach (var report in batch)
                {
                    if (!await producing.Buffer.Writer.WaitToWriteAsync(stop).ConfigureAwait(false))
                    {
                        return;
                    }

                    lock (gate)
                    {
                        stop.ThrowIfCancellationRequested();
                        producing.Admit(report);
                    }
                }
            }
        }
        catch (Exception) when (stop.IsCancellationRequested)
        {
            // Stopped while waiting for an event or for buffer room.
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

    // Called under the gate.
    private OperationResult Control(string operationId, JsonElement input)
    {
        if (run is not { } active)
        {
            return OperationResult.Failure(ErrorCodes.ProviderUnavailable, "The source is not running.");
        }

        var controller = active.Controller;
        switch (operationId)
        {
            case SimulationOperations.Step:
                if (!SimulationOperations.TryReadCount(input, SimulationOperations.MaximumStep, out var count))
                {
                    return InvalidInput();
                }

                if (controller.Step(count).Status != Simulation.Control.ControlStatus.Applied)
                {
                    return OperationResult.Failure(
                        ErrorCodes.ProviderFailure, "Stepping needs a paused source with room for the pending events.");
                }

                break;
            case SimulationOperations.Speed:
                if (!SimulationOperations.TryReadMember(input, "multiplier", out var multiplier)
                    || multiplier.ValueKind != JsonValueKind.Number
                    || multiplier.GetDouble() is not (>= SimulationOperations.MinimumSpeed and <= SimulationOperations.MaximumSpeed))
                {
                    return InvalidInput();
                }

                controller.SetSpeed(multiplier.GetDouble());
                break;
            case SimulationOperations.Scenario:
                if (!SimulationOperations.TryReadMember(input, "scenario", out var name)
                    || name.ValueKind != JsonValueKind.String
                    || !scenarios.ContainsKey(name.GetString()!))
                {
                    return InvalidInput();
                }

                controller.SelectScenario(name.GetString()!);
                break;
            default:
                if (!SimulationOperations.IsEmpty(input))
                {
                    return InvalidInput();
                }

                if (operationId == SimulationOperations.Pause)
                {
                    controller.Pause();
                }
                else if (operationId == SimulationOperations.Resume)
                {
                    controller.Resume();
                }
                else
                {
                    active.Reset();
                    resets++;
                }

                break;
        }

        ApplyControlHealth(active);
        var applied = controller.State;
        return Success(new { applied.Paused, applied.Speed, applied.Scenario, Generation = generation });
    }

    private OperationResult Sample(JsonElement input)
    {
        if (!SimulationOperations.TryReadCount(input, SimulationOperations.MaximumSample, out var count))
        {
            return InvalidInput();
        }

        var preview = new InspectionEventGenerator(seed, entities[0]);
        return Success(new { Samples = Enumerable.Range(0, count).Select(_ => preview.Next()).ToArray() });
    }

    private OperationResult Statistics(JsonElement input)
    {
        if (!SimulationOperations.IsEmpty(input))
        {
            return InvalidInput();
        }

        var counts = run is null ? finished : Add(finished, run.Statistics);
        return Success(new
        {
            counts.Attempted,
            counts.Suppressed,
            counts.Emitted,
            counts.Duplicate,
            counts.Delayed,
            counts.Malformed,
            Resets = resets,
        });
    }

    // Called under the gate. Interruption affects connectivity and so outranks the activity states.
    private void ApplyControlHealth(InspectionRun active)
    {
        var control = active.Controller.State;
        var (connectivity, activity, reason) = control switch
        {
            { Scenario: InspectionScenarios.Interrupted } =>
                (SourceConnectivity.Reconnecting, SourceActivity.Unavailable, "interrupted"),
            { Paused: true } => (SourceConnectivity.Connected, SourceActivity.Paused, "paused"),
            { Scenario: InspectionScenarios.Silent } => (SourceConnectivity.Connected, SourceActivity.Silent, "silent"),
            _ => (SourceConnectivity.Connected, SourceActivity.Active, "active"),
        };
        reason = $"{reason}-{control.Scenario}";
        var source = current.Sources[0];
        if (source.Connectivity != connectivity || source.Activity != activity || source.ReasonCode != reason)
        {
            Transition(connectivity, activity, reason);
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
        new([new SourceHealth(InspectionCatalog.ProviderId, connectivity, activity, reasonCode, time.GetUtcNow())]);

    // Delivers the newest pending state outside the gate, one publisher at a time, so handlers see them in order and may call back.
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
#pragma warning disable CA1031 // One subscriber must not stop the others or fault a control or producer.
                catch (Exception)
#pragma warning restore CA1031
                {
                }
            }
        }
    }
}
