using System.Globalization;
using Moav.Provider.Abstractions;
using Moav.Simulation.Anomalies;
using Moav.Simulation.Control;
using Moav.Simulation.Generators;
using Moav.Simulation.Scheduling;

namespace Moav.Provider.SyntheticUavA;

/// <summary>
/// The declarative engine of one provider instance in simulation mode. Created at the first start and kept across restarts, so
/// session generations only increase and statistics, pause state, speed and scenario are retained.
/// </summary>
internal sealed class SimulationCore
{
    internal const string NormalScenario = "normal";
    internal const string SilentScenario = "silent";
    internal const string InterruptedScenario = "interrupted";

    private readonly DatasetDefinition definition;
    private readonly int seed;
    private readonly TimeSpan[] periods;
    private DatasetGenerator generator;

    public SimulationCore(
        DatasetDefinition definition, int seed, TimeSpan? periodOverride, TimeProvider time, Func<string> newSessionId)
    {
        this.definition = definition;
        this.seed = seed;
        Start = time.GetUtcNow();
        generator = new DatasetGenerator(definition, seed, Start);
        periods = [.. generator.Periods.Select(p => periodOverride ?? p)];
        Scheduler = new SimulationScheduler(time, periods);
        Pipeline = new AnomalyPipeline(seed);
        var scenarios = new Dictionary<string, AnomalyPlan>(definition.Scenarios, StringComparer.Ordinal);
        if (periodOverride is { } period)
        {
            // Keep the delay window aligned with the first of every five reports.
            scenarios["late"] = new AnomalyPlan(scenarios["late"].Behaviors.Select(b =>
                b with { Start = period, Duration = period, RepeatEvery = period * 5 }));
        }

        Replay = new ReplayJournal(definition.ProviderId, definition.DatasetRevision, "a-scenarios-r1", seed, periods[0], "speed");
        Controller = new SimulationController(Scheduler, Pipeline, scenarios, NormalScenario, _ => newSessionId(), Replay, Start);
    }

    /// <summary>Makes controls atomic with the sampling of an event.</summary>
    public Lock Gate { get; } = new();

    public SimulationScheduler Scheduler { get; }

    public AnomalyPipeline Pipeline { get; }

    public ReplayJournal Replay { get; }

    public SimulationController Controller { get; }

    /// <summary>Source time of logical zero for the current lifecycle start.</summary>
    public DateTimeOffset Start { get; private set; }

    /// <summary>The production loop of the latest session, awaited by the next one so two loops never share the scheduler.</summary>
    public Task Producing { get; set; } = Task.CompletedTask;

    /// <summary>Opens a new session generation for a lifecycle restart, with source time from <paramref name="start"/>.</summary>
    public void Restart(DateTimeOffset start)
    {
        lock (Gate)
        {
            Start = start;
            generator = new DatasetGenerator(definition, seed, start);
            Controller.Reset(start);
        }
    }

    /// <summary>
    /// Samples a scheduled event and applies the active scenario. Returns the occurrences to emit with the source session of
    /// their generation. Call under <see cref="Gate"/>.
    /// </summary>
    public (IReadOnlyList<AnomalyEmission> Emissions, string SessionId) Produce(ScheduledEvent scheduled)
    {
        Controller.RecordEvent(scheduled);
        var sample = generator.Sample(scheduled);
        return (sample is null ? [] : Pipeline.Stage(sample.ToAnomalyItem()), Controller.State.SessionId);
    }

    public IncomingReport ToReport(AnomalyItem item, string sessionId)
    {
        var report = definition.Entities.Single(e => e.Id == item.EntityId).Reports.Single(r => r.Id == item.ReportId);
        return new IncomingReport(
            item.ProviderId, item.EntityId, item.ReportId, report.SchemaVersion, item.Data, item.SourceTimestamp, sessionId,
            item.ObservationId);
    }

    /// <summary>
    /// The first <paramref name="count"/> events of the first report stream of the current start, without anomalies. Publishes
    /// nothing and does not move the live generators.
    /// </summary>
    public IReadOnlyList<object> Sample(int count)
    {
        var preview = new DatasetGenerator(definition, seed, Start);
        return [.. Enumerable.Range(1, count).Select(sequence =>
        {
            var sample = preview.Sample(new ScheduledEvent(0, sequence, periods[0] * sequence, 1))!;
            return (object)new
            {
                entityId = sample.EntityId,
                reportId = sample.ReportId,
                sourceTimestamp = sample.SourceTimestamp.ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", CultureInfo.InvariantCulture),
                data = sample.Data,
            };
        })];
    }
}
