using System.Text.Json;
using Moav.Simulation.Scheduling;

namespace Moav.Simulation.Control;

/// <summary>Commands are ordered by application, including multiple commands between two samples.</summary>
public sealed record ReplayInput(long Order, long AfterEvents, TimeSpan Position, string Command, JsonElement Arguments);

public sealed record ReplaySession(
    string ProviderId, string EngineVersion, string DatasetRevision, string ScenarioRevision, int Seed,
    DateTimeOffset Start, TimeSpan Period, SimulationState Initial, IReadOnlyList<ReplayInput> Inputs, long SkippedInputs);

/// <summary>Per-provider replay history across resets and lifecycle starts. Snapshots own their input lists.</summary>
public sealed class ReplayJournal(string providerId, string datasetRevision, string scenarioRevision, int seed, TimeSpan period, string speedMember = "multiplier")
{
    private const int MaximumSessions = 16;
    private const int MaximumInputs = 1024;
    private readonly Lock gate = new();
    private readonly Queue<ReplaySession> history = new();
    private readonly Queue<ReplayInput> inputs = new();
    private ReplaySession? current;
    private long order;
    private long events;

    internal string SpeedMember { get; } = speedMember;

    internal TimeSpan Position { get; private set; }

    public IReadOnlyList<ReplaySession> Snapshot()
    {
        lock (gate)
        {
            return current is null ? [] : [.. history, Capture()];
        }
    }

    internal void Begin(SimulationState state, DateTimeOffset start)
    {
        lock (gate)
        {
            if (current is not null)
            {
                history.Enqueue(Capture());
                if (history.Count >= MaximumSessions)
                {
                    history.Dequeue();
                }
            }

            current = new(providerId, SimulationEngine.Version, datasetRevision, scenarioRevision, seed,
                start, period, state, [], 0);
            inputs.Clear();
            events = order = 0;
            Position = TimeSpan.Zero;
        }
    }

    internal void Sampled(TimeSpan elapsed)
    {
        events++;
        Position = elapsed;
    }

    internal void Append(string command, object? arguments)
    {
        lock (gate)
        {
            if (inputs.Count == MaximumInputs)
            {
                inputs.Dequeue();
            }

            inputs.Enqueue(new(++order, events, Position, command, JsonSerializer.SerializeToElement(arguments ?? new { })));
        }
    }

    private ReplaySession Capture() => current! with { Inputs = inputs.ToArray(), SkippedInputs = order - inputs.Count };
}
