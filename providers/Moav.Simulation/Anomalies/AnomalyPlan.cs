namespace Moav.Simulation.Anomalies;

/// <summary>Anomaly behaviors. The declaration order is the fixed order in which the pipeline applies them.</summary>
public enum AnomalyKind
{
    /// <summary>Stops all production of the selected source or entity.</summary>
    Silence,

    /// <summary>Withholds the selected report.</summary>
    SuppressReport,

    /// <summary>Removes an optional field.</summary>
    SuppressField,

    /// <summary>Sets a field to a schema-permitted null.</summary>
    NullValue,

    /// <summary>Replaces a field with an unexpected but schema-valid number.</summary>
    OutOfRange,

    /// <summary>Replaces a field with a value of another JSON type.</summary>
    InvalidType,

    /// <summary>Removes a required field.</summary>
    MissingRequiredField,

    /// <summary>Omits the source time.</summary>
    OmitSourceTime,

    /// <summary>Emits the occurrence twice with one observation ID.</summary>
    RepeatObservationId,

    /// <summary>Holds an occurrence back until newer ones of the same report were emitted.</summary>
    DelayOlder,

    /// <summary>Emits several occurrences at once, each with its own observation ID.</summary>
    Burst,
}

/// <summary>Selection of what a behavior applies to. An omitted member selects everything.</summary>
public sealed record AnomalyTarget(
    string? ProviderId = null, string? EntityId = null, string? ReportId = null, string? GeneratorId = null);

/// <summary>One configured behavior with its selection, probability and logical timeline.</summary>
public sealed record AnomalyBehavior
{
    /// <summary>Stable ID, unique in its plan. The behavior's random stream derives from it.</summary>
    public required string Id { get; init; }

    public required AnomalyKind Kind { get; init; }

    public AnomalyTarget Target { get; init; } = new();

    public double Probability { get; init; } = 1;

    /// <summary>Delay between activation and the first window.</summary>
    public TimeSpan Start { get; init; }

    /// <summary>Window length. Omitted means until stopped.</summary>
    public TimeSpan? Duration { get; init; }

    /// <summary>Makes the timeline repeat with this period.</summary>
    public TimeSpan? RepeatEvery { get; init; }

    /// <summary>Number of windows of a repeating timeline. Omitted means no end.</summary>
    public int? RepeatCount { get; init; }

    /// <summary>Maximum number of occurrences the behavior changes.</summary>
    public int? Limit { get; init; }

    /// <summary>JSON Pointer of the affected field. Alternative to <see cref="AnomalyTarget.GeneratorId"/>.</summary>
    public string? Field { get; init; }

    /// <summary>Replacement number for <see cref="AnomalyKind.OutOfRange"/>.</summary>
    public double? Value { get; init; }

    /// <summary>Newer occurrences to emit first, for <see cref="AnomalyKind.DelayOlder"/>.</summary>
    public int? DelayBy { get; init; }

    /// <summary>Total occurrences for <see cref="AnomalyKind.Burst"/>.</summary>
    public int? Copies { get; init; }
}

/// <summary>A plan that failed validation. <see cref="Member"/> names the offending member in camelCase.</summary>
public sealed class AnomalyPlanException : ArgumentException
{
    public AnomalyPlanException()
    {
    }

    public AnomalyPlanException(string message)
        : base(message)
    {
    }

    public AnomalyPlanException(string message, Exception innerException)
        : base(message, innerException)
    {
    }

    public AnomalyPlanException(int index, string member, string message)
        : base($"Behavior {index}, {member}: {message}")
    {
        Index = index;
        Member = member;
        Reason = message;
    }

    public int Index { get; }

    public string Member { get; } = string.Empty;

    public string Reason { get; } = string.Empty;
}

/// <summary>An immutable, validated list of behaviors in application order.</summary>
public sealed class AnomalyPlan
{
    public const int MaximumBehaviors = 32;
    public const int MaximumDelayBy = 1000;
    public const int MaximumCopies = 1000;

    public AnomalyPlan(IEnumerable<AnomalyBehavior> behaviors)
    {
        ArgumentNullException.ThrowIfNull(behaviors);
        Behaviors = Array.AsReadOnly(behaviors.ToArray());
        Validate(Behaviors);
    }

    /// <summary>Normal production.</summary>
    public static AnomalyPlan Empty { get; } = new([]);

    public IReadOnlyList<AnomalyBehavior> Behaviors { get; }

    internal static bool UsesField(AnomalyKind kind) => kind is AnomalyKind.SuppressField or AnomalyKind.NullValue
        or AnomalyKind.OutOfRange or AnomalyKind.InvalidType or AnomalyKind.MissingRequiredField;

    private static void Validate(IReadOnlyList<AnomalyBehavior> behaviors)
    {
        if (behaviors.Count > MaximumBehaviors)
        {
            throw new AnomalyPlanException(MaximumBehaviors, "behaviors", $"at most {MaximumBehaviors} behaviors are allowed");
        }

        var ids = new HashSet<string>(StringComparer.Ordinal);
        for (var i = 0; i < behaviors.Count; i++)
        {
            var b = behaviors[i];
            void Require(bool condition, string member, string message)
            {
                if (!condition)
                {
                    throw new AnomalyPlanException(i, member, message);
                }
            }

            Require(!string.IsNullOrEmpty(b.Id) && ids.Add(b.Id), "id", "a unique ID is required");
            Require(Enum.IsDefined(b.Kind), "type", "unknown behavior");
            Require(i == 0 || behaviors[i - 1].Kind <= b.Kind, "type", $"behaviors must be listed in application order: {string.Join(", ", Enum.GetNames<AnomalyKind>())}");
            Require(b.Probability is >= 0 and <= 1, "probability", "must be between 0 and 1");
            Require(b.Start >= TimeSpan.Zero, "startMs", "must not be negative");
            Require(b.Duration is null || b.Duration > TimeSpan.Zero, "durationMs", "must be positive");
            Require(b.RepeatEvery is null || (b.Duration is not null && b.RepeatEvery > b.Duration), "repeatEveryMs", "requires a duration and must exceed it");
            Require(b.RepeatCount is null || (b.RepeatCount >= 1 && b.RepeatEvery is not null), "repeatCount", "must be positive and requires repeatEveryMs");
            Require(b.Limit is null or >= 1, "limit", "must be positive");

            var target = b.Target;
            Require(target is not null, "target", "is required");
            Require(b.Kind != AnomalyKind.Silence || (target!.ReportId is null && target.GeneratorId is null), "target", "silence selects a source or entity only");
            if (UsesField(b.Kind))
            {
                Require(b.Field is not null || target!.GeneratorId is not null, "field", "a field or a target generator is required");
                Require(b.Field is null || IsPointer(b.Field), "field", "must be a non-root JSON Pointer");
            }
            else
            {
                Require(b.Field is null, "field", "is not used by this behavior");
            }

            Require(b.Kind == AnomalyKind.OutOfRange ? b.Value is { } v && double.IsFinite(v) : b.Value is null, "value", "is required for outOfRange only");
            Require(b.Kind == AnomalyKind.DelayOlder ? b.DelayBy is >= 1 and <= MaximumDelayBy : b.DelayBy is null, "delayBy", $"1..{MaximumDelayBy}, for delayOlder only");
            Require(b.Kind == AnomalyKind.Burst ? b.Copies is >= 2 and <= MaximumCopies : b.Copies is null, "copies", $"2..{MaximumCopies}, for burst only");
        }
    }

    private static bool IsPointer(string value)
    {
        if (value.Length == 0 || value[0] != '/')
        {
            return false;
        }

        for (var i = 0; i < value.Length; i++)
        {
            if (value[i] == '~' && (i + 1 == value.Length || value[i + 1] is not ('0' or '1')))
            {
                return false;
            }
        }

        return true;
    }
}
