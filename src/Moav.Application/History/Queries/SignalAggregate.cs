using System.Text.Json;
using Moav.Application.History.Models;
using Moav.Contracts.Catalog;
using Moav.Contracts.History;
using Moav.Contracts.Observations;

namespace Moav.Application.History.Queries;

/// <summary>One ordered series across raw page boundaries. Only selected observations survive a page.</summary>
public sealed class SignalAggregate(SignalKey key, DateTimeOffset from, DateTimeOffset to, long widthTicks, int bucketCount)
{
    private readonly NumericAccumulator[] buckets = [.. Enumerable.Range(0, bucketCount).Select(_ => new NumericAccumulator())];
    private readonly List<RawItem<SignalObservation>> transitions = [];
    private RawItem<SignalObservation>? previous;
    private SignalDescriptor? original;

    public bool HasDescriptor => original != null;

    public bool Accepts(SignalDescriptor descriptor)
    {
        if (ReferenceEquals(original, descriptor))
        {
            return true;
        }
        original ??= descriptor;
        return original.ReportId == descriptor.ReportId && original.ValueType == descriptor.ValueType && original.Unit == descriptor.Unit &&
            (descriptor.ValueType != LogicalValueType.Enum ||
                (original.EnumValues ?? []).ToHashSet(StringComparer.Ordinal).SetEquals(descriptor.EnumValues ?? [])) &&
            (widthTicks == 0 ? descriptor.ValueType is LogicalValueType.Boolean or LogicalValueType.Enum :
                descriptor.ValueType is LogicalValueType.Int32 or LogicalValueType.UInt32 or LogicalValueType.Int64
                or LogicalValueType.UInt64 or LogicalValueType.Decimal or LogicalValueType.Float32 or LogicalValueType.Float64);
    }

    /// <summary>Returns true when a previous observation or a transition consumes an output slot.</summary>
    public bool Add(HistoryItem<SignalObservation> row, SignalDescriptor descriptor, bool isPrevious, CancellationToken token)
    {
        var observation = row.Observation;
        var item = new RawItem<SignalObservation>(observation, new(row.Position.Lineage, row.Position.Token),
            row.Timestamp, row.UsedReceiptFallback);
        if (isPrevious)
        {
            previous = item;
            return true;
        }
        if (widthTicks > 0)
        {
            buckets[(row.Timestamp - from).Ticks / widthTicks].Add(item, descriptor, token);
            return false;
        }
        var prior = (transitions.LastOrDefault() ?? previous)?.Observation;
        if (prior != null && prior.Availability == observation.Availability &&
            (prior.Value is { } a && observation.Value is { } b ? JsonElement.DeepEquals(a, b) : prior.Value == null && observation.Value == null))
        {
            return false;
        }

        transitions.Add(item);
        return true;
    }

    public RawSeries<SignalKey, SignalObservation> Finish(CancellationToken token)
    {
        var result = new RawSeries<SignalKey, SignalObservation>(key, transitions, previous);
        if (widthTicks == 0)
        {
            return result;
        }

        var output = new NumericBucket[buckets.Length];
        var start = from;
        for (int i = 0; i < buckets.Length; i++)
        {
            token.ThrowIfCancellationRequested();
            var end = i == buckets.Length - 1 ? to : start.AddTicks(widthTicks);
            output[i] = buckets[i].Finish(start, end);
            start = end;
        }
        return result with { Buckets = output };
    }
}
