using System.Collections.Immutable;
using Moav.Contracts.Identity;
using Moav.Contracts.Quality;
using Moav.Contracts.Subscriptions;

namespace Moav.Application.History.Models;

public sealed record ReportStreamKey(string ProviderId, string? EntityId, string ReportId);
public enum HistoryClock { Source, Received, Effective }
public enum HistoryMode { Raw }

/// <summary>UTC [From, To). Required flags must all be present, excluded flags must all be absent.</summary>
public sealed record RawQuery<TKey>(
    ImmutableArray<TKey> Streams, DateTimeOffset From, DateTimeOffset To,
    HistoryClock TimeBasis = HistoryClock.Source, HistoryMode Mode = HistoryMode.Raw,
    QualityPolicy QualityPolicy = QualityPolicy.AllObservations, bool IncludePrevious = false,
    StoragePosition? Boundary = null, int Limit = 10_000,
    ObservationFlags Required = ObservationFlags.None, ObservationFlags Excluded = ObservationFlags.None, HistoryKey? After = null)
    where TKey : notnull
{
    // Request a count in the same snapshot as the first page of a long scan.
    public bool CountMatches { get; init; }

    public const int MaximumItems = 10_000;

    public void Validate()
    {
        if (Streams.IsDefaultOrEmpty || Streams.Any(key => key switch
        {
            StreamKey signal => !signal.IsValid,
            ReportStreamKey report => !new StreamKey(report.ProviderId, report.EntityId, report.ReportId).IsValid,
            _ => true,
        }) || Streams.Distinct().Count() != Streams.Length)
        {
            throw new ArgumentException("Specify distinct, valid stream keys.", nameof(Streams));
        }
        if (From.Offset != TimeSpan.Zero || To.Offset != TimeSpan.Zero || From >= To)
        {
            throw new ArgumentException("Expected a nonempty UTC interval.", nameof(From));
        }
        if (!Enum.IsDefined(TimeBasis))
        {
            throw new ArgumentOutOfRangeException(nameof(TimeBasis));
        }
        if (Mode != HistoryMode.Raw)
        {
            throw new ArgumentOutOfRangeException(nameof(Mode));
        }
        if (!Enum.IsDefined(QualityPolicy))
        {
            throw new ArgumentOutOfRangeException(nameof(QualityPolicy));
        }
        const ObservationFlags supported = ObservationFlags.Duplicate | ObservationFlags.OutOfOrder |
            ObservationFlags.SourceTimeUnavailable | ObservationFlags.OutsideExpectedRange;
        if (((Required | Excluded) & ~supported) != 0 || (Required & Excluded) != 0 ||
            (QualityPolicy != QualityPolicy.AllObservations && Required.HasFlag(ObservationFlags.Duplicate)) ||
            (QualityPolicy == QualityPolicy.ValidMeasurements && Required.HasFlag(ObservationFlags.OutOfOrder)))
        {
            throw new ArgumentException("Unsupported or conflicting flag filters.", nameof(Required));
        }
        ArgumentOutOfRangeException.ThrowIfLessThan(Limit, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(Limit, MaximumItems);
    }
}

public sealed record HistoryItem<T>(T Observation, StoragePosition Position, DateTimeOffset Timestamp, bool UsedReceiptFallback);
public sealed record HistorySeries<TKey, T>(TKey Stream, ImmutableArray<HistoryItem<T>> Items, HistoryItem<T>? Previous);

/// <summary>Series follow request order. Previous items count against the global limit.
/// MissingSourceCount counts otherwise matching omissions received within the requested interval.</summary>
public sealed record RawPage<TKey, T>(PositionStatus Status, StoragePosition Boundary, ImmutableArray<HistorySeries<TKey, T>> Series,
    bool Truncated, int MissingSourceCount, HistoryKey? Next = null)
{
    public long? MatchingRows { get; init; }
}

public sealed record HistoryKey(long Ticks, long Order, string Id)
{
    public bool Precedes(long ticks, long order, string id) =>
        Ticks < ticks || (Ticks == ticks && (Order < order || (Order == order && string.CompareOrdinal(Id, id) < 0)));
}
