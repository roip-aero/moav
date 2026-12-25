using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Moav.Simulation.Anomalies;

/// <summary>One occurrence offered to the pipeline. <see cref="Elapsed"/> is logical time since the session started.</summary>
/// <remarks><c>GeneratorFields</c> optionally maps a generator ID to the JSON Pointer of its value in <c>Data</c>.</remarks>
public sealed record AnomalyItem(
    string ProviderId,
    string? EntityId,
    string ReportId,
    string ObservationId,
    DateTimeOffset? SourceTimestamp,
    JsonElement Data,
    TimeSpan Elapsed,
    long Generation = 1,
    IReadOnlyDictionary<string, string>? GeneratorFields = null);

/// <summary>One occurrence to emit, in emission order.</summary>
public sealed record AnomalyEmission(AnomalyItem Item, bool IsDuplicate = false, bool IsDelayed = false, bool IsMalformed = false);

/// <summary>
/// Cumulative counts of occurrences. <c>Attempted = Emitted + Suppressed + Pending</c> always holds.
/// </summary>
/// <remarks>
/// <c>Attempted</c> counts offered occurrences plus the extra ones created by repeat and burst. <c>Suppressed</c> counts
/// occurrences that will never be emitted, including overflow and reset discards. <c>Delayed</c> counts occurrences held back.
/// <c>SuppressedFields</c> counts optional fields removed. <c>Overflowed</c> is the part of <c>Suppressed</c> lost because the
/// delayed buffer was full. <c>Pending</c> includes delayed occurrences and the batch awaiting channel admission.
/// </remarks>
public sealed record AnomalyStatistics(
    long Attempted,
    long Suppressed,
    long Emitted,
    long Duplicate,
    long Delayed,
    long Malformed,
    long SuppressedFields,
    long Overflowed,
    int Pending);

/// <summary>
/// Applies an <see cref="AnomalyPlan"/> to occurrences before emission. Thread safe. Every decision depends only on the
/// seed, the plan and the ordered inputs: each behavior draws from its own stream, once per selected occurrence inside its
/// window, whether or not another behavior drops that occurrence.
/// </summary>
public sealed class AnomalyPipeline
{
    public const int DefaultDelayedCapacity = 64;

    private readonly Lock gate = new();
    private readonly long seed;
    private readonly int capacity;
    private readonly Queue<AnomalyEmission> pending = new();
    private readonly List<Held> held = [];
    private BehaviorState[] states = [];
    private AnomalyPlan plan = AnomalyPlan.Empty;
    private long generation = 1;
    private long attempted;
    private long suppressed;
    private long emitted;
    private long duplicate;
    private long delayed;
    private long malformed;
    private long suppressedFields;
    private long overflowed;

    public AnomalyPipeline(long seed, int delayedCapacity = DefaultDelayedCapacity)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(delayedCapacity);
        this.seed = seed;
        capacity = delayedCapacity;
    }

    public AnomalyStatistics Statistics
    {
        get
        {
            lock (gate)
            {
                return new(attempted, suppressed, emitted, duplicate, delayed, malformed, suppressedFields, overflowed, held.Count + pending.Count);
            }
        }
    }

    /// <summary>Replaces the active plan at once. Timelines are relative to <paramref name="at"/>.</summary>
    public void Activate(AnomalyPlan next, TimeSpan at = default)
    {
        ArgumentNullException.ThrowIfNull(next);
        lock (gate)
        {
            plan = next;
            Arm(at);
            ReleaseSoon(_ => true);
        }
    }

    /// <summary>Stops one behavior. Occurrences it holds follow the next newer one of their report.</summary>
    public bool Stop(string behaviorId)
    {
        lock (gate)
        {
            var state = Array.Find(states, s => s.Behavior.Id == behaviorId && !s.Stopped);
            if (state is null)
            {
                return false;
            }

            state.Stopped = true;
            ReleaseSoon(h => h.BehaviorId == behaviorId);
            return true;
        }
    }

    /// <summary>Returns to normal production.</summary>
    public void StopAll() => Activate(AnomalyPlan.Empty);

    /// <summary>
    /// Starts a new session generation: the plan restarts from logical zero with fresh streams and limits, held
    /// occurrences are counted as suppressed, and statistics are kept.
    /// </summary>
    public void Reset(long newGeneration)
    {
        lock (gate)
        {
            generation = newGeneration;
            suppressed += held.Count;
            held.Clear();
            Arm(TimeSpan.Zero);
        }
    }

    /// <summary>Releases every held occurrence, oldest first.</summary>
    public IReadOnlyList<AnomalyEmission> Flush()
    {
        lock (gate)
        {
            var output = held.Select(h => h.Emission).ToList();
            held.Clear();
            Count(output);
            return output;
        }
    }

    /// <summary>Direct delivery. The caller accepts the full batch on return.</summary>
    public IReadOnlyList<AnomalyEmission> Process(AnomalyItem item)
    {
        lock (gate)
        {
            var batch = Generate(item);
            Count(batch);
            return batch;
        }
    }

    /// <summary>Stages one batch for a bounded writer. Confirm each successful write in order.</summary>
    public IReadOnlyList<AnomalyEmission> Stage(AnomalyItem item)
    {
        lock (gate)
        {
            if (pending.Count != 0)
            {
                throw new InvalidOperationException("The previous batch is still pending.");
            }

            var batch = Generate(item);
            foreach (var emission in batch)
            {
                pending.Enqueue(emission);
            }

            return batch;
        }
    }

    public void ConfirmAdmission()
    {
        lock (gate)
        {
            var emission = pending.Dequeue();
            emitted++;
            duplicate += emission.IsDuplicate ? 1 : 0;
            malformed += emission.IsMalformed ? 1 : 0;
        }
    }

    /// <summary>Finalizes an interrupted writer, including occurrences still waiting for a newer report.</summary>
    public void AbandonPending()
    {
        lock (gate)
        {
            suppressed += pending.Count + held.Count;
            pending.Clear();
            held.Clear();
        }
    }

    private List<AnomalyEmission> Generate(AnomalyItem item)
    {
        ArgumentNullException.ThrowIfNull(item);
        attempted++;
        if (item.Generation != generation)
        {
            // A late occurrence of an earlier session is never emitted, and never silently.
            suppressed++;
            return [];
        }

        var decided = new List<(BehaviorState State, string? Field)>();
        foreach (var state in states)
        {
            if (state.Selects(item, out var field) && state.IsActive(item.Elapsed)
                && state.Random.NextDouble() < state.Behavior.Probability
                && (state.Behavior.Limit is not { } limit || state.Applied < limit))
            {
                decided.Add((state, field));
            }
        }

        if (decided.Count > 0 && decided[0].State.Behavior.Kind is AnomalyKind.Silence or AnomalyKind.SuppressReport)
        {
            decided[0].State.Applied++;
            suppressed++;
            return [];
        }

        return Emit(item, decided);
    }

    private List<AnomalyEmission> Emit(AnomalyItem item, List<(BehaviorState State, string? Field)> decided)
    {
        JsonNode? data = null;
        var sourceTimestamp = item.SourceTimestamp;
        var isMalformed = false;
        var repeat = false;
        var copies = 1;
        BehaviorState? delay = null;

        foreach (var (state, field) in decided)
        {
            var behavior = state.Behavior;
            var applied = true;
            if (AnomalyPlan.UsesField(behavior.Kind))
            {
                data ??= JsonNode.Parse(item.Data.GetRawText());
                applied = field is not null && Mutate(data, field, behavior);
                if (applied && behavior.Kind == AnomalyKind.SuppressField)
                {
                    suppressedFields++;
                }

                isMalformed |= applied && behavior.Kind is AnomalyKind.InvalidType or AnomalyKind.MissingRequiredField;
            }
            else if (behavior.Kind == AnomalyKind.OmitSourceTime)
            {
                applied = sourceTimestamp is not null;
                sourceTimestamp = null;
            }
            else if (behavior.Kind == AnomalyKind.RepeatObservationId)
            {
                // Several matching behaviors still add one repeat, so only the first one counts it.
                applied = !repeat;
                repeat = true;
            }
            else if (behavior.Kind == AnomalyKind.DelayOlder)
            {
                applied = delay is null;
                delay ??= state;
            }
            else if (behavior.Kind == AnomalyKind.Burst)
            {
                applied = copies == 1;
                if (applied)
                {
                    copies = behavior.Copies!.Value;
                }
            }

            if (applied)
            {
                state.Applied++;
            }
        }

        var changed = item with
        {
            SourceTimestamp = sourceTimestamp,
            Data = data is null ? item.Data : JsonSerializer.SerializeToElement(data),
        };
        var group = new List<AnomalyEmission> { new(changed, IsMalformed: isMalformed) };
        if (repeat)
        {
            group.Add(new(changed, IsDuplicate: true, IsMalformed: isMalformed));
        }

        for (var copy = 1; copy < copies; copy++)
        {
            var observationId = string.Create(CultureInfo.InvariantCulture, $"{item.ObservationId}~{copy}");
            group.Add(new(changed with { ObservationId = observationId }, IsMalformed: isMalformed));
        }

        attempted += group.Count - 1;
        if (delay is not null)
        {
            foreach (var emission in group)
            {
                if (held.Count < capacity)
                {
                    held.Add(new Held(emission with { IsDelayed = true }, delay.Behavior.Id, delay.Behavior.DelayBy!.Value));
                    delayed++;
                }
                else
                {
                    suppressed++;
                    overflowed++;
                }
            }

            return [];
        }

        // These are newer than anything held for the same report, so held occurrences may now be due.
        for (var i = 0; i < held.Count; i++)
        {
            var older = held[i];
            if (older.Emission.Item.ProviderId == item.ProviderId
                && older.Emission.Item.EntityId == item.EntityId && older.Emission.Item.ReportId == item.ReportId
                && --older.Remaining <= 0)
            {
                group.Add(older.Emission);
                held.RemoveAt(i--);
            }
        }

        return group;
    }

    private void Count(List<AnomalyEmission> output)
    {
        emitted += output.Count;
        duplicate += output.Count(e => e.IsDuplicate);
        malformed += output.Count(e => e.IsMalformed);
    }

    private void Arm(TimeSpan origin) =>
        states = [.. plan.Behaviors.Select(b => new BehaviorState(b, new StableRandom(seed, $"anomaly/{b.Id}"), origin))];

    private void ReleaseSoon(Func<Held, bool> selected)
    {
        foreach (var entry in held.Where(selected))
        {
            entry.Remaining = 1;
        }
    }

    private static bool Mutate(JsonNode? root, string pointer, AnomalyBehavior behavior)
    {
        var segments = pointer[1..].Split('/')
            .Select(s => s.Replace("~1", "/", StringComparison.Ordinal).Replace("~0", "~", StringComparison.Ordinal))
            .ToArray();
        var node = root;
        foreach (var segment in segments[..^1])
        {
            if (!TryChild(node, segment, out node))
            {
                return false;
            }
        }

        var name = segments[^1];
        if (!TryChild(node, name, out var current))
        {
            return false;
        }

        var remove = behavior.Kind is AnomalyKind.SuppressField or AnomalyKind.MissingRequiredField;
        var replacement = behavior.Kind switch
        {
            AnomalyKind.OutOfRange => JsonValue.Create(behavior.Value!.Value),
            // A number where anything else was expected, and a string where a number was.
            AnomalyKind.InvalidType => current?.GetValueKind() == JsonValueKind.Number || current is null
                ? JsonValue.Create("invalid")
                : (JsonNode)JsonValue.Create(0),
            _ => null,
        };

        if (node is JsonObject container)
        {
            if (remove)
            {
                return container.Remove(name);
            }

            container[name] = replacement;
        }
        else
        {
            var array = (JsonArray)node!;
            var index = int.Parse(name, CultureInfo.InvariantCulture);
            if (remove)
            {
                array.RemoveAt(index);
            }
            else
            {
                array[index] = replacement;
            }
        }

        return true;
    }

    private static bool TryChild(JsonNode? node, string segment, out JsonNode? child)
    {
        child = null;
        if (node is JsonObject container)
        {
            return container.TryGetPropertyValue(segment, out child);
        }

        if (node is JsonArray array && int.TryParse(segment, NumberStyles.None, CultureInfo.InvariantCulture, out var index)
            && index < array.Count)
        {
            child = array[index];
            return true;
        }

        return false;
    }

    private sealed class Held(AnomalyEmission emission, string behaviorId, int remaining)
    {
        public AnomalyEmission Emission { get; } = emission;

        public string BehaviorId { get; } = behaviorId;

        public int Remaining { get; set; } = remaining;
    }

    private sealed class BehaviorState(AnomalyBehavior behavior, StableRandom random, TimeSpan origin)
    {
        public AnomalyBehavior Behavior { get; } = behavior;

        public StableRandom Random { get; } = random;

        public int Applied { get; set; }

        public bool Stopped { get; set; }

        public bool Selects(AnomalyItem item, out string? field)
        {
            var target = Behavior.Target;
            field = Behavior.Field;
            if ((target.ProviderId is not null && target.ProviderId != item.ProviderId)
                || (target.EntityId is not null && target.EntityId != item.EntityId)
                || (target.ReportId is not null && target.ReportId != item.ReportId))
            {
                return false;
            }

            if (target.GeneratorId is null)
            {
                return true;
            }

            if (item.GeneratorFields is null || !item.GeneratorFields.TryGetValue(target.GeneratorId, out var pointer))
            {
                return false;
            }

            field ??= pointer;
            return true;
        }

        public bool IsActive(TimeSpan elapsed)
        {
            var since = elapsed - origin - Behavior.Start;
            if (Stopped || since < TimeSpan.Zero)
            {
                return false;
            }

            if (Behavior.RepeatEvery is { } every)
            {
                if (Behavior.RepeatCount is { } count && since.Ticks / every.Ticks >= count)
                {
                    return false;
                }

                since = TimeSpan.FromTicks(since.Ticks % every.Ticks);
            }

            return Behavior.Duration is not { } duration || since < duration;
        }
    }
}
