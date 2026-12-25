using Moav.Simulation.Anomalies;
using Moav.Simulation.Scheduling;

namespace Moav.Simulation.Control;

/// <summary>Why a control call was or was not applied.</summary>
public enum ControlStatus
{
    Applied,

    /// <summary>Step was requested while running.</summary>
    NotPaused,

    /// <summary>A step count or speed outside its bounds.</summary>
    InvalidArgument,

    UnknownScenario,

    /// <summary>The entire step request would exceed the pending event limit.</summary>
    StepCapacityExceeded,
}

/// <summary>Controllable state of one simulated source.</summary>
public sealed record SimulationState(string SessionId, long Generation, bool Paused, double Speed, string Scenario);

/// <summary>State after the call. A rejected call changes nothing.</summary>
public sealed record ControlResult(ControlStatus Status, SimulationState State);

/// <summary>Cumulative statistics. A reset never clears them.</summary>
public sealed record SimulationStatistics(AnomalyStatistics Anomalies, long Resets);

/// <summary>
/// The control state machine of one source: pause, resume, step, reset, speed and scenario selection over its scheduler and
/// anomaly pipeline. No call waits for the producer, so controls stay usable while paused. Change state through this class
/// only. A producer restarts its generation when <see cref="ScheduledEvent.Generation"/> increases.
/// </summary>
public sealed class SimulationController
{
    public const int MaximumStep = 100;
    public const int SessionHistory = 1024;

    private readonly ReplayJournal? replay;
    private DateTimeOffset start;
    private readonly Lock gate = new();
    private readonly SimulationScheduler scheduler;
    private readonly AnomalyPipeline pipeline;
    private readonly Dictionary<string, AnomalyPlan> scenarios;
    private readonly Func<long, string> newSessionId;
    private readonly Dictionary<string, long> sessions = new(StringComparer.Ordinal);
    private readonly Queue<string> sessionOrder = new();
    private string sessionId = string.Empty;
    private string scenario;

    /// <remarks><c>newSessionId</c> names a generation's session. The default is random, apart from deterministic content.</remarks>
    public SimulationController(
        SimulationScheduler scheduler,
        AnomalyPipeline pipeline,
        IReadOnlyDictionary<string, AnomalyPlan> scenarios,
        string initialScenario,
        Func<long, string>? newSessionId = null, ReplayJournal? replay = null, DateTimeOffset start = default)
    {
        ArgumentNullException.ThrowIfNull(scheduler);
        ArgumentNullException.ThrowIfNull(pipeline);
        ArgumentNullException.ThrowIfNull(scenarios);
        ArgumentNullException.ThrowIfNull(initialScenario);
        this.replay = replay;
        this.start = start;
        this.scheduler = scheduler;
        this.pipeline = pipeline;
        this.scenarios = new Dictionary<string, AnomalyPlan>(scenarios, StringComparer.Ordinal);
        this.newSessionId = newSessionId ?? (_ => Guid.NewGuid().ToString("N"));
        scenario = initialScenario;
        pipeline.Reset(scheduler.Generation);
        pipeline.Activate(this.scenarios[initialScenario], scheduler.Position);
        OpenSession(scheduler.Generation);
        replay?.Begin(Current(), start);
    }

    /// <summary>Record at sampling under the provider lock. A scheduler event may already be waiting for that lock.</summary>
    public void RecordEvent(ScheduledEvent scheduled)
    {
        ArgumentNullException.ThrowIfNull(scheduled);
        lock (gate)
        {
            if (scheduled.Generation == scheduler.Generation)
            {
                replay?.Sampled(scheduled.Elapsed);
            }
        }
    }

    public SimulationState State
    {
        get
        {
            lock (gate)
            {
                return Current();
            }
        }
    }

    public SimulationStatistics Statistics
    {
        get
        {
            lock (gate)
            {
                return new(pipeline.Statistics, scheduler.Generation - 1);
            }
        }
    }

    public IReadOnlyCollection<string> Scenarios => scenarios.Keys;

    /// <summary>Generation of a session of this source, or null when unknown.</summary>
    public long? GenerationOf(string sourceSessionId)
    {
        lock (gate)
        {
            return sessions.TryGetValue(sourceSessionId, out var generation) ? generation : null;
        }
    }

    public ControlResult Pause() => Apply("pause", null, () =>
    {
        scheduler.Pause();
        return ControlStatus.Applied;
    });

    public ControlResult Resume() => Apply("resume", null, () =>
    {
        scheduler.Resume();
        return ControlStatus.Applied;
    });

    public ControlResult Step(int count = 1) => Apply("step", new { count }, () =>
        count is < 1 or > MaximumStep ? ControlStatus.InvalidArgument
        : scheduler.Step(count) ? ControlStatus.Applied
        : scheduler.IsPaused ? ControlStatus.StepCapacityExceeded : ControlStatus.NotPaused);

    public ControlResult SetSpeed(double speed) => Apply("speed", new Dictionary<string, double> { [replay?.SpeedMember ?? "multiplier"] = speed }, () =>
    {
        if (speed is not (>= SimulationScheduler.MinimumMultiplier and <= SimulationScheduler.MaximumMultiplier))
        {
            return ControlStatus.InvalidArgument;
        }

        scheduler.SetMultiplier(speed);
        return ControlStatus.Applied;
    });

    /// <summary>Activates a scenario from the next event on.</summary>
    public ControlResult SelectScenario(string name) => Apply("scenario", new { scenario = name }, () =>
    {
        if (name is null || !scenarios.TryGetValue(name, out var plan))
        {
            return ControlStatus.UnknownScenario;
        }

        pipeline.Activate(plan, replay?.Position ?? scheduler.Position);
        scenario = name;
        return ControlStatus.Applied;
    });

    /// <summary>
    /// Opens a new session with the next generation and rewinds logical time. Pause state, speed, scenario and cumulative
    /// statistics are kept; the scenario timeline restarts.
    /// </summary>
    public ControlResult Reset(DateTimeOffset? epoch = null) => Apply("reset", null, () =>
    {
        // The pipeline first: an occurrence of the old generation processed in between is then counted as stale.
        var next = scheduler.Generation + 1;
        pipeline.Reset(next);
        scheduler.Reset();
        OpenSession(next);
        start = epoch ?? start;
        return ControlStatus.Applied;
    });

    private ControlResult Apply(string name, object? arguments, Func<ControlStatus> command)
    {
        lock (gate)
        {
            var status = command();
            var state = Current();
            if (status == ControlStatus.Applied)
            {
                replay?.Append(name, arguments);
                if (name == "reset")
                {
                    replay?.Begin(state, start);
                }
            }

            return new ControlResult(status, state);
        }
    }

    private SimulationState Current() =>
        new(sessionId, scheduler.Generation, scheduler.IsPaused, scheduler.Multiplier, scenario);

    private void OpenSession(long generation)
    {
        sessionId = newSessionId(generation);
        sessions.Add(sessionId, generation);
        sessionOrder.Enqueue(sessionId);
        if (sessionOrder.Count > SessionHistory)
        {
            sessions.Remove(sessionOrder.Dequeue());
        }
    }
}
