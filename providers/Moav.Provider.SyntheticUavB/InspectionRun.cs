using System.Diagnostics.CodeAnalysis;
using System.Text.Json;
using System.Threading.Channels;
using Moav.Contracts.Serialization;
using Moav.Provider.Abstractions;
using Moav.Simulation.Anomalies;
using Moav.Simulation.Control;
using Moav.Simulation.Scheduling;

namespace Moav.Provider.SyntheticUavB;

/// <summary>
/// One start-to-stop cycle: its clock, anomaly pipeline, controls, report buffer and event generators. A reset opens a new
/// session inside the same run. Members that touch generation state are called under the provider's lock.
/// </summary>
[SuppressMessage("Design", "CA1001:Types that own disposable fields should be disposable",
    Justification = "The token source has no timer or wait handle; disposing it would race a later cancel.")]
internal sealed class InspectionRun
{
    private readonly TimeProvider time;
    private readonly string[] entities;
    private readonly int seed;
    private readonly int schemaVersion;
    private readonly AnomalyPipeline pipeline;
    private readonly CancellationTokenSource stopping = new();
    private InspectionEventGenerator[] generators;
    private DateTimeOffset epoch;

    public InspectionRun(
        TimeProvider time,
        TimeSpan period,
        int capacity,
        int seed,
        string[] entities,
        int schemaVersion,
        IReadOnlyDictionary<string, AnomalyPlan> scenarios,
        Func<long, string> newSessionId)
    {
        this.time = time;
        this.entities = entities;
        this.seed = seed;
        this.schemaVersion = schemaVersion;
        Scheduler = new SimulationScheduler(time, [.. entities.Select(_ => period)]);
        pipeline = new AnomalyPipeline(seed);
        Controller = new SimulationController(Scheduler, pipeline, scenarios, InspectionScenarios.Normal, newSessionId);
        Buffer = Channel.CreateBounded<IncomingReport>(new BoundedChannelOptions(capacity)
        {
            SingleReader = true,
            SingleWriter = true,
            FullMode = BoundedChannelFullMode.Wait,
        });
        epoch = time.GetUtcNow();
        generators = CreateGenerators();
        Stopping = stopping.Token;
    }

    public SimulationScheduler Scheduler { get; }

    public SimulationController Controller { get; }

    public Channel<IncomingReport> Buffer { get; }

    public CancellationToken Stopping { get; }

    /// <summary>True after release: buffered reports are not delivered.</summary>
    public bool Abandoned { get; private set; }

    public AnomalyStatistics Statistics => pipeline.Statistics;

    public void Reset()
    {
        Controller.Reset();
        epoch = time.GetUtcNow();
        generators = CreateGenerators();
    }

    /// <summary>Generates the scheduled event and applies the active scenario. Empty for an event of an earlier session.</summary>
    public IReadOnlyList<IncomingReport> Produce(ScheduledEvent scheduled)
    {
        var state = Controller.State;
        if (scheduled.Generation != state.Generation)
        {
            return [];
        }

        var item = new AnomalyItem(
            InspectionCatalog.ProviderId,
            entities[scheduled.Stream],
            InspectionCatalog.ReportId,
            entities.Length == 1 ? $"b-{scheduled.Sequence}" : $"{entities[scheduled.Stream]}-{scheduled.Sequence}",
            epoch + scheduled.Elapsed,
            JsonSerializer.SerializeToElement(generators[scheduled.Stream].Next(), MoavJson.Options),
            scheduled.Elapsed,
            state.Generation);
        return
        [
            .. pipeline.Process(item).Select(emission => new IncomingReport(
                emission.Item.ProviderId,
                emission.Item.EntityId,
                emission.Item.ReportId,
                schemaVersion,
                emission.Item.Data,
                emission.Item.SourceTimestamp,
                state.SessionId,
                emission.Item.ObservationId)),
        ];
    }

    /// <summary>Ends production and returns the final counts; reports still held back are counted as suppressed.</summary>
    public AnomalyStatistics Stop(bool abandon)
    {
        Abandoned = abandon;
        stopping.Cancel();
        Buffer.Writer.TryComplete();
        pipeline.Reset(Scheduler.Generation + 1);
        return pipeline.Statistics;
    }

    private InspectionEventGenerator[] CreateGenerators() =>
        [.. entities.Select(entity => new InspectionEventGenerator(seed, entity))];
}
