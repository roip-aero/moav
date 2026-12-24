using System.Text.Json.Serialization;
using Moav.Contracts.Quality;
using Moav.Contracts.Subscriptions;

namespace Moav.Contracts.History;

public enum TimeBasis { Source, Received, Effective }
public enum QueryMode { Raw }

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record SignalKey(string ProviderId, string? EntityId, string SignalId);

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record ReportKey(string ProviderId, string? EntityId, string ReportId);

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record HistoryQuery<TKey>(IReadOnlyList<TKey> Streams, string From, string To,
    TimeBasis TimeBasis = TimeBasis.Source, QueryMode Mode = QueryMode.Raw,
    QualityPolicy QualityPolicy = QualityPolicy.AllObservations, bool IncludePrevious = false, int Limit = 10_000,
    string? Cursor = null)
{
    public ObservationFlags RequiredFlags { get; init; }
    public ObservationFlags ExcludedFlags { get; init; }
}

public sealed record RawItem<T>(T Observation, HistoryPosition Position, DateTimeOffset Timestamp, bool UsedReceiptFallback);
public sealed record RawSeries<TKey, T>(TKey Stream, IReadOnlyList<RawItem<T>> Items, RawItem<T>? Previous);
public sealed record HistoryResult<TKey, T>(IReadOnlyList<RawSeries<TKey, T>> Items, HistoryAvailability Metadata,
    bool HasMore, int MissingSourceCount, string? NextCursor = null);
