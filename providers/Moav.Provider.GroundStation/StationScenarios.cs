using Moav.Simulation.Anomalies;

namespace Moav.Provider.GroundStation;

/// <summary>The fixed scenarios of the station. Every behavior is deterministic (probability 1) so counts are exact.</summary>
internal static class StationScenarios
{
    public const string Normal = "normal";
    public const string Silent = "silent";
    public const string Interrupted = "interrupted";

    private const string Depth = "/queueDepth";

    public static IReadOnlyDictionary<string, AnomalyPlan> Create(TimeSpan period)
    {
        static AnomalyPlan Plan(AnomalyKind kind, string? field = null, double? value = null, int? copies = null) =>
            new([new AnomalyBehavior { Id = $"station.{kind}", Kind = kind, Field = field, Value = value, Copies = copies }]);

        return new Dictionary<string, AnomalyPlan>(StringComparer.Ordinal)
        {
            [Normal] = AnomalyPlan.Empty,
            [Silent] = Plan(AnomalyKind.Silence),
            [Interrupted] = Plan(AnomalyKind.Silence),
            ["burst"] = Plan(AnomalyKind.Burst, copies: 5),
            ["suppress-field"] = Plan(AnomalyKind.SuppressField, "/openViews"),
            ["duplicate"] = Plan(AnomalyKind.RepeatObservationId),
            // Holds the first of every three reports until the next one has been emitted.
            ["late"] = new([new AnomalyBehavior
            {
                Id = "station.late",
                Kind = AnomalyKind.DelayOlder,
                DelayBy = 1,
                Start = period,
                Duration = period,
                RepeatEvery = period * 3,
            }]),
            ["malformed"] = Plan(AnomalyKind.InvalidType, Depth),
            ["null"] = Plan(AnomalyKind.NullValue, Depth),
            ["out-of-range"] = Plan(AnomalyKind.OutOfRange, Depth, value: 9999),
            ["no-source-time"] = Plan(AnomalyKind.OmitSourceTime),
        };
    }
}
