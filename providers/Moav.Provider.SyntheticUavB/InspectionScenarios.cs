using Moav.Simulation.Anomalies;

namespace Moav.Provider.SyntheticUavB;

/// <summary>The fixed scenarios of source B. Every behavior is deterministic (probability 1) so counts are exact.</summary>
internal static class InspectionScenarios
{
    public const string Normal = "normal";
    public const string Silent = "silent";
    public const string Interrupted = "interrupted";

    private const string Score = "/summary/score";

    public static readonly string[] Names =
    [
        Normal, Silent, Interrupted, "burst", "suppress-field", "duplicate", "late", "malformed", "null", "out-of-range",
        "no-source-time",
    ];

    public static IReadOnlyDictionary<string, AnomalyPlan> Create(TimeSpan period)
    {
        static AnomalyPlan Plan(AnomalyKind kind, string? field = null, double? value = null, int? copies = null) =>
            new([new AnomalyBehavior { Id = $"b.{kind}", Kind = kind, Field = field, Value = value, Copies = copies }]);

        return new Dictionary<string, AnomalyPlan>(StringComparer.Ordinal)
        {
            [Normal] = AnomalyPlan.Empty,
            [Silent] = Plan(AnomalyKind.Silence),
            [Interrupted] = Plan(AnomalyKind.Silence),
            ["burst"] = Plan(AnomalyKind.Burst, copies: 5),
            ["suppress-field"] = Plan(AnomalyKind.SuppressField, "/summary/note"),
            ["duplicate"] = Plan(AnomalyKind.RepeatObservationId),
            // Holds the first of every three events until the next one has been emitted.
            ["late"] = new([new AnomalyBehavior
            {
                Id = "b.late",
                Kind = AnomalyKind.DelayOlder,
                DelayBy = 1,
                Start = period,
                Duration = period,
                RepeatEvery = period * 3,
            }]),
            ["malformed"] = Plan(AnomalyKind.InvalidType, Score),
            ["null"] = Plan(AnomalyKind.NullValue, Score),
            ["out-of-range"] = Plan(AnomalyKind.OutOfRange, Score, value: 9999),
            ["no-source-time"] = Plan(AnomalyKind.OmitSourceTime),
        };
    }
}
