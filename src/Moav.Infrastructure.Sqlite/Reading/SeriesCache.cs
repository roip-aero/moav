using System.Text.Json;
using Microsoft.Data.Sqlite;
using Moav.Application.History.Models;
using Moav.Contracts.Quality;

namespace Moav.Infrastructure.Sqlite;

/// <summary>One report occurrence with its requested signals, in signal ID order.</summary>
internal sealed record CachedReport(long Time, long Order, string Reference, string Revision, string Gateway, long Sequence,
    Validity Validity, CachedSignal[] Signals);

/// <summary><paramref name="Slot"/> is the signal's rank by ID within its segment.</summary>
internal readonly record struct CachedSignal(int Slot, long? Source, long Received, long Effective, JsonElement? Value,
    Availability Availability, ObservationFlags Flags);

/// <summary>
/// Decoded occurrences of one report stream and signal set. It is complete for every row at or below <see cref="High"/>
/// received from <see cref="Floor"/> on and ordered at or before <see cref="Frontier"/> by (receipt, position).
/// </summary>
internal sealed class SeriesSegment
{
    public required string Lineage { get; init; }
    public required long Floor { get; set; }
    public required (long Time, long Order) Frontier { get; set; }
    public required long High { get; set; }
    public required long Generation { get; set; }
    public List<CachedReport> Reports { get; } = [];
    public long Signals { get; set; }
    public long Used { get; set; }
    /// <summary>No longer in the cache: a scan still reading it must not grow it.</summary>
    public bool Evicted { get; set; }

    /// <summary>Index of the first report at or after the key.</summary>
    public int Find((long Time, long Order) key)
    {
        int low = 0, high = Reports.Count;
        while (low < high)
        {
            var middle = (low + high) >>> 1;
            if ((Reports[middle].Time, Reports[middle].Order).CompareTo(key) < 0)
            {
                low = middle + 1;
            }
            else
            {
                high = middle;
            }
        }
        return low;
    }
}

/// <summary>
/// Long receipt-time scans repeat almost the same range over immutable rows, and reading those from a database at its
/// retention size costs seconds. Segments keep what a scan has already read. Rows only ever disappear (retention counts
/// each removal in retention_generation) or appear above the segment's position, so every use can bring a segment
/// exactly up to the reader's snapshot. The caller holds <see cref="Gate"/> throughout and never waits for it.
/// </summary>
internal sealed class SeriesCache
{
    /// <summary>Shorter ranges are cheap to read from the database.</summary>
    public static readonly TimeSpan MinimumRange = TimeSpan.FromMinutes(10);

    // Enough for twenty signals recorded five times a second for an hour, in some tens of megabytes.
    private const long DefaultCapacity = 500_000;
    private const int MaximumSegments = 64;
    private const int MaximumValues = 4096;
    private const long MaximumCatchUp = 200_000;

    private readonly Dictionary<(string Provider, string? Entity, string Report, string Signals), SeriesSegment> segments = [];
    private readonly Dictionary<string, JsonElement> values = new(StringComparer.Ordinal);
    private long total;
    private long uses;

    public Lock Gate { get; } = new();
    public long Capacity { get; set; } = DefaultCapacity;

    public void Clear()
    {
        segments.Clear();
        values.Clear();
        total = 0;
    }

    /// <summary>Short values repeat heavily; one parsed element serves them all.</summary>
    public JsonElement Value(string text)
    {
        if (text.Length > 24)
        {
            return JsonElement.Parse(text);
        }
        if (!values.TryGetValue(text, out var value))
        {
            value = JsonElement.Parse(text);
            if (values.Count < MaximumValues)
            {
                values.Add(text, value);
            }
        }
        return value;
    }

    /// <summary>Appends at the frontier. False when there is no room, which leaves the segment as it was.</summary>
    public bool TryAppend(SeriesSegment segment, CachedReport report)
    {
        while (segment.Evicted || total + report.Signals.Length > Capacity)
        {
            if (segment.Evicted || !EvictOldest(segment))
            {
                return false;
            }
        }
        segment.Reports.Add(report);
        segment.Frontier = (report.Time, report.Order);
        segment.Signals += report.Signals.Length;
        total += report.Signals.Length;
        return true;
    }

    private bool EvictOldest(SeriesSegment keep)
    {
        var oldest = segments.Where(s => s.Value != keep).OrderBy(s => s.Value.Used).FirstOrDefault();
        if (oldest.Value is null)
        {
            return false;
        }
        Remove(oldest.Key);
        return true;
    }

    private void Remove((string Provider, string? Entity, string Report, string Signals) key)
    {
        if (segments.Remove(key, out var segment))
        {
            segment.Evicted = true;
            total -= segment.Signals;
        }
    }

    private void RemoveFirst(SeriesSegment segment, int count)
    {
        for (var i = 0; i < count; i++)
        {
            var signals = segment.Reports[i].Signals.Length;
            segment.Signals -= signals;
            total -= signals;
        }
        segment.Reports.RemoveRange(0, count);
    }

    /// <summary>
    /// The segment for one scan, matching the snapshot of <paramref name="tx"/> up to <paramref name="end"/>, or null when
    /// the database alone has to answer. Only the first page of a scan creates or replaces a segment.
    /// </summary>
    /// <param name="tx">The reader's snapshot.</param>
    /// <param name="stream">Report stream and requested signal IDs, sorted ordinally.</param>
    /// <param name="query">The page being read.</param>
    /// <param name="lineage">The database's lineage.</param>
    /// <param name="end">The scan's pinned position.</param>
    /// <param name="load">Reads rows appended above a position that belong inside the segment.</param>
    public SeriesSegment? Open<TKey>(SqliteTransaction tx, (string Provider, string? Entity, string Report, IReadOnlyList<string> Signals) stream,
        RawQuery<TKey> query, string lineage, long end, Func<SeriesSegment, long, IEnumerable<CachedReport>> load) where TKey : notnull
    {
        // Lengths keep distinct ID lists distinct.
        var key = (stream.Provider, stream.Entity, stream.Report, string.Concat(stream.Signals.Select(s => $"{s.Length}:{s}")));
        using var state = SqliteHistoryStore.Prepare(tx, "SELECT retention_generation FROM storage");
        var generation = (long)state.ExecuteScalar()!;
        var from = query.From.UtcTicks;
        if (segments.TryGetValue(key, out var segment))
        {
            if (segment.Lineage != lineage || (query.After is null && (from < segment.Floor || end - segment.High > MaximumCatchUp)))
            {
                Remove(key);
                segment = null;
            }
            // An older snapshot may still see rows that were dropped here, or starts before what is kept.
            else if (generation < segment.Generation || from < segment.Floor || end - segment.High > MaximumCatchUp)
            {
                return null;
            }
        }
        if (segment is null)
        {
            if (query.After is not null)
            {
                return null;
            }
            if (segments.Count >= MaximumSegments)
            {
                Remove(segments.MinBy(s => s.Value.Used).Key);
            }
            segments.Add(key, segment = new()
            {
                Lineage = lineage,
                Floor = from,
                Frontier = (from, 0),
                High = end,
                Generation = generation,
            });
        }
        segment.Used = ++uses;

        if (end > segment.High)
        {
            // Appended since: only a receipt clock behind the frontier puts such a row inside the segment.
            foreach (var report in load(segment, end).ToList())
            {
                var at = segment.Find((report.Time, report.Order));
                segment.Reports.Insert(at, report);
                segment.Signals += report.Signals.Length;
                total += report.Signals.Length;
            }
            segment.High = end;
        }
        if (generation != segment.Generation)
        {
            if (!Retain(tx, segment, stream))
            {
                Remove(key);
                return null;
            }
            segment.Generation = generation;
        }
        // A rolling window leaves rows behind; keep a minute for readers that started a little earlier.
        var floor = from - TimeSpan.TicksPerMinute;
        if (query.After is null && floor > segment.Floor)
        {
            RemoveFirst(segment, segment.Find((floor, 0)));
            segment.Floor = floor;
        }
        // Nothing held reaches this scan, as after a long pause: start over from its beginning, or it could never grow.
        if (query.After is null && segment.Frontier.CompareTo((from, 0L)) < 0)
        {
            RemoveFirst(segment, segment.Reports.Count);
            (segment.Floor, segment.Frontier) = (from, (from, 0));
        }
        return segment;
    }

    /// <summary>Drops what retention removed. False unless the rest is exactly what the database still holds.</summary>
    private bool Retain(SqliteTransaction tx, SeriesSegment segment,
        (string Provider, string? Entity, string Report, IReadOnlyList<string> Signals) stream)
    {
        const string Stream = "FROM reports r INDEXED BY report_received WHERE r.provider=$provider AND r.entity IS $entity AND r.report=$report";
        using var first = SqliteHistoryStore.Prepare(tx, $"SELECT r.received,r.position {Stream} ORDER BY r.received,r.position LIMIT 1",
            "$provider", "$entity", "$report");
        first.Parameters["$provider"].Value = stream.Provider;
        first.Parameters["$entity"].Value = (object?)stream.Entity ?? DBNull.Value;
        first.Parameters["$report"].Value = stream.Report;
        using (var row = first.ExecuteReader())
        {
            RemoveFirst(segment, row.Read() ? segment.Find((row.GetInt64(0), row.GetInt64(1))) : segment.Reports.Count);
        }

        var names = string.Join(',', stream.Signals.Select((_, i) => $"$s{i}"));
        // Only fixed fragments and parameter names are interpolated.
        using var count = SqliteHistoryStore.Prepare(tx, $"""
            SELECT count(*) {Stream} AND r.received>=$floor AND (r.received,r.position)<=($time,$order) AND r.position<=$high
            AND EXISTS(SELECT 1 FROM signals s WHERE s.position=r.position AND +s.signal IN ({names}))
            """, ["$provider", "$entity", "$report", "$floor", "$time", "$order", "$high", .. stream.Signals.Select((_, i) => $"$s{i}")]);
        object?[] bound = [stream.Provider, stream.Entity, stream.Report, segment.Floor, segment.Frontier.Time,
            segment.Frontier.Order, segment.High, .. stream.Signals];
        for (var i = 0; i < bound.Length; i++)
        {
            count.Parameters[i].Value = bound[i] ?? DBNull.Value;
        }
        return (long)count.ExecuteScalar()! == segment.Reports.Count;
    }
}
