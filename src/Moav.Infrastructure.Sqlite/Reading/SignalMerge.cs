using System.Collections.Immutable;
using System.Globalization;
using System.Text;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using Moav.Application.History.Models;
using Moav.Contracts.Observations;
using Moav.Contracts.Quality;

namespace Moav.Infrastructure.Sqlite;

public sealed partial class SqliteHistoryStore
{
    private readonly SeriesCache series = new();

    /// <summary>Observations the series cache may hold.</summary>
    internal long SeriesCacheCapacity
    {
        set => series.Capacity = value;
    }

    /// <summary>Observations served from the series cache.</summary>
    internal long SeriesCacheHits { get; private set; }

    /// <summary>Requested signals of one origin that one report stream carries, each with its request index.</summary>
    private sealed record SignalGroup(string Provider, string? Entity, string Report, List<(string Id, int Stream)> Signals);

    private sealed record PageFilter(ObservationFlags Required, ObservationFlags Excluded, bool ValidOnly)
    {
        public bool Matches(Validity validity, in CachedSignal signal) =>
            (signal.Flags & Required) == Required && (signal.Flags & Excluded) == 0 &&
            (!ValidOnly || (validity == Validity.Valid && signal.Availability == Availability.Present));
    }

    /// <summary>
    /// Groups the requested streams by the report that carries them. Null when a catalog moved a signal between reports:
    /// its rows then need a sort of their own. A stream that was never recorded belongs to no group.
    /// </summary>
    private static List<SignalGroup>? Groups<TKey>(SqliteTransaction tx, ImmutableArray<TKey> streams,
        Func<TKey, (string Provider, string? Entity, string Id)> key, CancellationToken token)
    {
        using var parents = Prepare(tx, "SELECT DISTINCT report FROM streams WHERE provider=$provider AND signal=$id AND entity IS $entity LIMIT 2",
            "$provider", "$entity", "$id");
        var groups = new Dictionary<(string Provider, string? Entity, string Report), SignalGroup>();
        for (var i = 0; i < streams.Length; i++)
        {
            token.ThrowIfCancellationRequested();
            var stream = key(streams[i]);
            Bind(parents, stream.Provider, stream.Entity, stream.Id);
            using var row = parents.ExecuteReader();
            if (!row.Read())
            {
                continue;
            }
            var report = row.GetString(0);
            if (row.Read())
            {
                return null;
            }
            var origin = (stream.Provider, stream.Entity, report);
            if (!groups.TryGetValue(origin, out var group))
            {
                groups.Add(origin, group = new(stream.Provider, stream.Entity, report, []));
            }
            group.Signals.Add((stream.Id, i));
        }
        // Slot order is signal ID order.
        foreach (var group in groups.Values)
        {
            group.Signals.Sort((a, b) => StringComparer.Ordinal.Compare(a.Id, b.Id));
        }
        return [.. groups.Values];
    }

    /// <summary>A statement over one report stream; the reader's rows are one signal of one report each.</summary>
    private static SqliteCommand SignalRows(SqliteTransaction tx, SignalGroup group, string select, string where, string order,
        params (string Name, object? Value)[] extra)
    {
        var args = new List<(string Name, object? Value)>
        {
            ("$provider", group.Provider), ("$entity", group.Entity), ("$report", group.Report),
        };
        var names = new StringBuilder();
        var slots = new StringBuilder("CASE s.signal");
        for (var i = 0; i < group.Signals.Count; i++)
        {
            args.Add(($"$s{i}", group.Signals[i].Id));
            names.Append(i == 0 ? "" : ",").Append("$s").Append(i);
            slots.Append(CultureInfo.InvariantCulture, $" WHEN $s{i} THEN {i}");
        }
        slots.Append(" END");
        // +s.signal keeps one primary-key range per report rather than one index seek per requested signal.
        // Only fixed fragments and parameter names are interpolated. All caller values are parameters.
        return Query(tx, $"""
            SELECT {select.Replace("{slot}", slots.ToString(), StringComparison.Ordinal)}
            FROM reports r {where.Split('|')[0]}
            CROSS JOIN identities i ON i.position=r.position
            CROSS JOIN signals s ON s.position=r.position AND +s.signal IN ({names})
            WHERE r.provider=$provider AND r.entity IS $entity AND r.report=$report AND {where.Split('|')[1]} {order}
            """, [.. args, .. extra]);
    }

    private const string OccurrenceColumns = """
        r.position,r.received,i.ref,r.revision,r.gateway,r.sequence,r.validity,{slot},
        s.source,s.received,s.effective,s.value,s.availability,s.flags
        """;

    /// <summary>Folds the rows of each report into one occurrence, in the reader's order.</summary>
    private sealed class OccurrenceReader(SqliteDataReader row, SeriesCache? values) : IDisposable
    {
        private readonly List<CachedSignal> signals = [];
        private bool more = row.Read();
        private string revision = "";
        private string gateway = "";

        public CachedReport? Next()
        {
            if (!more)
            {
                return null;
            }
            signals.Clear();
            long order = row.GetInt64(0), time = row.GetInt64(1);
            var reference = row.GetString(2);
            // Both repeat from report to report.
            revision = Same(revision, row.GetString(3));
            gateway = Same(gateway, row.GetString(4));
            long sequence = row.GetInt64(5);
            var validity = (Validity)row.GetInt32(6);
            do
            {
                JsonElement? value = null;
                if (!row.IsDBNull(11))
                {
                    var text = row.GetString(11);
                    value = values?.Value(text) ?? JsonElement.Parse(text);
                }
                signals.Add(new(row.GetInt32(7), row.IsDBNull(8) ? null : row.GetInt64(8), row.GetInt64(9), row.GetInt64(10),
                    value, (Availability)row.GetInt32(12), (ObservationFlags)row.GetInt32(13)));
                more = row.Read();
            }
            while (more && row.GetInt64(0) == order);
            // Children are stored in declaration order, pages are ordered by signal ID.
            signals.Sort(static (a, b) => a.Slot.CompareTo(b.Slot));
            return new(time, order, reference, revision, gateway, sequence, validity, [.. signals]);
        }

        private static string Same(string known, string read) => string.Equals(known, read, StringComparison.Ordinal) ? known : read;

        public void Dispose() => row.Dispose();
    }

    /// <summary>
    /// One walk over a report stream, yielding its requested signals in (receipt, position, signal ID) order: first what
    /// the segment holds, then the database from there on, which extends the segment.
    /// </summary>
    private sealed class SignalCursor<TKey>(SqliteTransaction tx, SignalGroup group, SeriesSegment? segment, SeriesCache cache,
        RawQuery<TKey> query, long end, PageFilter filter, string sqlFilter) : IDisposable where TKey : notnull
    {
        private readonly List<SignalObservation> occurrence = [];
        private readonly List<int> streams = [];
        private int next;
        private int cached = -1;
        private bool fromSegment = segment is not null;
        private bool extending;
        private SqliteCommand? command;
        private OccurrenceReader? reader;

        public long Time { get; private set; }
        public long Order { get; private set; }
        public SignalObservation Current => occurrence[next - 1];
        public int Stream => streams[next - 1];
        public StoragePosition? Position { get; set; }
        public long Hits { get; private set; }

        public bool MoveNext()
        {
            while (next == occurrence.Count)
            {
                if (Read() is not { } report)
                {
                    return false;
                }
                Load(report);
            }
            next++;
            return true;
        }

        private (long Time, long Order) Start =>
            query.After is { } after && after.Ticks >= query.From.UtcTicks ? (after.Ticks, after.Order) : (query.From.UtcTicks, 0);

        private CachedReport? Read()
        {
            if (fromSegment)
            {
                if (cached < 0)
                {
                    cached = segment!.Find(Start);
                }
                while (cached < segment!.Reports.Count)
                {
                    var report = segment.Reports[cached++];
                    if (report.Time >= query.To.UtcTicks)
                    {
                        return null;
                    }
                    if (report.Order <= end)
                    {
                        Hits += report.Signals.Length;
                        return report;
                    }
                }
                fromSegment = false;
            }
            if (reader is null)
            {
                Open();
            }
            var read = reader!.Next();
            if (extending)
            {
                if (read is null)
                {
                    // Everything received before the end of the range is now held.
                    if ((query.To.UtcTicks, 0L).CompareTo(segment!.Frontier) > 0)
                    {
                        segment.Frontier = (query.To.UtcTicks, 0);
                    }
                }
                else
                {
                    extending = cache.TryAppend(segment!, read);
                }
            }
            return read;
        }

        private void Open()
        {
            // With a segment, rows are read unfiltered from its frontier, or from the page cursor when that is further on.
            var start = Start;
            var held = segment is not null && segment.Frontier.CompareTo(start) >= 0;
            var (time, order) = held ? segment!.Frontier : start;
            // Rows may join the segment only while nothing is skipped between its frontier and them.
            extending = held && segment!.High == end;
            var where = $"""
                INDEXED BY report_received|r.position<=$end AND r.received<$to AND r.received>=$lower
                AND (r.received,r.position){(held ? ">" : ">=")}($time,$order){(segment is null ? sqlFilter : "")}
                """;
            command = SignalRows(tx, group, OccurrenceColumns, where, "ORDER BY r.received,r.position",
                ("$end", end), ("$to", query.To.UtcTicks), ("$lower", Math.Max(query.From.UtcTicks, time)),
                ("$time", time), ("$order", order), ("$required", (int)filter.Required), ("$excluded", (int)filter.Excluded));
            reader = new(command.ExecuteReader(), segment is null ? null : cache);
        }

        private void Load(CachedReport report)
        {
            occurrence.Clear();
            streams.Clear();
            next = 0;
            Order = report.Order;
            Time = report.Time;
            Position = null;
            foreach (var signal in report.Signals)
            {
                var (id, stream) = group.Signals[signal.Slot];
                if (filter.Matches(report.Validity, signal) && (query.After is not { } after || after.Precedes(Time, Order, id)))
                {
                    occurrence.Add(new(group.Provider, group.Entity, id, group.Report, report.Reference, report.Revision, report.Gateway,
                        report.Sequence, signal.Source is { } source ? SqliteHistoryStore.Time(source) : null,
                        SqliteHistoryStore.Time(signal.Received), SqliteHistoryStore.Time(signal.Effective), signal.Value,
                        signal.Availability, report.Validity, signal.Flags));
                    streams.Add(stream);
                }
            }
        }

        public void Dispose()
        {
            reader?.Dispose();
            command?.Dispose();
        }
    }

    /// <summary>Matching rows of one group: those the segment holds plus a count of the rest of the range.</summary>
    private static long Count<TKey>(SqliteTransaction tx, SignalGroup group, SeriesSegment? segment, RawQuery<TKey> query, long end,
        PageFilter filter, string sqlFilter) where TKey : notnull
    {
        long held = 0, time = query.From.UtcTicks, order = 0;
        if (segment is not null && segment.Frontier.Time >= time)
        {
            for (var i = segment.Find((time, 0)); i < segment.Reports.Count && segment.Reports[i].Time < query.To.UtcTicks; i++)
            {
                var report = segment.Reports[i];
                if (report.Order > end)
                {
                    continue;
                }
                foreach (var signal in report.Signals)
                {
                    held += filter.Matches(report.Validity, signal) ? 1 : 0;
                }
            }
            (time, order) = segment.Frontier;
        }
        if (time >= query.To.UtcTicks)
        {
            return held;
        }
        using var count = SignalRows(tx, group, "count(*)", $"""
            INDEXED BY report_received|r.position<=$end AND r.received<$to AND r.received>=$time
            AND (r.received,r.position)>($time,$order){sqlFilter}
            """, "", ("$end", end), ("$to", query.To.UtcTicks), ("$time", time), ("$order", order),
            ("$required", (int)filter.Required), ("$excluded", (int)filter.Excluded));
        return held + (long)count.ExecuteScalar()!;
    }

    /// <summary>Rows appended above the segment's position that belong inside what it already covers.</summary>
    private IEnumerable<CachedReport> Appended(SqliteTransaction tx, SignalGroup group, SeriesSegment segment, long end)
    {
        // The position range is small; no receipt index is wanted.
        using var command = SignalRows(tx, group, OccurrenceColumns, """
            NOT INDEXED|r.position>$high AND r.position<=$end AND r.received>=$floor AND (r.received,r.position)<=($time,$order)
            """, "ORDER BY r.position", ("$high", segment.High), ("$end", end), ("$floor", segment.Floor),
            ("$time", segment.Frontier.Time), ("$order", segment.Frontier.Order));
        using var reader = new OccurrenceReader(command.ExecuteReader(), series);
        while (reader.Next() is { } report)
        {
            yield return report;
        }
    }

    /// <summary>
    /// A receipt-time page without predecessors. Streams sharing a report cost one walk instead of one each.
    /// </summary>
    private RawPage<TKey, SignalObservation> MergeSignals<TKey>(SqliteTransaction tx, RawQuery<TKey> query,
        StoragePosition boundary, long end, ObservationFlags excluded, List<SignalGroup> groups,
        CancellationToken token) where TKey : notnull
    {
        // Another scan using the cache is not worth waiting for; the database answers just as well.
        var keeping = query.To - query.From >= SeriesCache.MinimumRange && Recording && series.Gate.TryEnter();
        try
        {
            return MergeSignals(tx, query, boundary, end, excluded, groups, keeping, token);
        }
        finally
        {
            if (keeping)
            {
                series.Gate.Exit();
            }
        }
    }

    private RawPage<TKey, SignalObservation> MergeSignals<TKey>(SqliteTransaction tx, RawQuery<TKey> query,
        StoragePosition boundary, long end, ObservationFlags excluded, List<SignalGroup> groups, bool keeping,
        CancellationToken token) where TKey : notnull
    {
        var filter = new PageFilter(query.Required, excluded, query.QualityPolicy == Moav.Contracts.Subscriptions.QualityPolicy.ValidMeasurements);
        var sqlFilter = " AND (s.flags & $required)=$required AND (s.flags & $excluded)=0" + (filter.ValidOnly
            ? $" AND r.validity={(int)Validity.Valid} AND s.availability={(int)Availability.Present}"
            : "");
        var items = query.Streams.Select(_ => new List<HistoryItem<SignalObservation>>()).ToArray();
        var queue = new PriorityQueue<SignalCursor<TKey>, (long Time, long Order, string Id)>(Comparer<(long Time, long Order, string Id)>.Create(
            (a, b) => (a.Time, a.Order).CompareTo((b.Time, b.Order)) is var result && result != 0
                ? result : StringComparer.Ordinal.Compare(a.Id, b.Id)));
        var cursors = new List<SignalCursor<TKey>>();
        long? matching = query.CountMatches ? 0 : null;

        void Advance(SignalCursor<TKey> cursor)
        {
            token.ThrowIfCancellationRequested();
            if (cursor.MoveNext())
            {
                queue.Enqueue(cursor, (cursor.Time, cursor.Order, cursor.Current.SignalId));
            }
        }

        try
        {
            foreach (var group in groups)
            {
                token.ThrowIfCancellationRequested();
                var segment = keeping
                    ? series.Open(tx, (group.Provider, group.Entity, group.Report, [.. group.Signals.Select(s => s.Id)]), query,
                        boundary.Lineage, end, (held, through) => Appended(tx, group, held, through))
                    : null;
                if (matching != null)
                {
                    matching += Count(tx, group, segment, query, end, filter, sqlFilter);
                }
                var cursor = new SignalCursor<TKey>(tx, group, segment, series, query, end, filter, sqlFilter);
                cursors.Add(cursor);
                Advance(cursor);
            }

            HistoryKey? tail = null;
            for (var n = 0; n < query.Limit && queue.TryDequeue(out var cursor, out var head); n++)
            {
                var position = cursor.Position ??= Position(boundary.Lineage, head.Order);
                items[cursor.Stream].Add(new(cursor.Current, position, Time(head.Time), false));
                tail = new(head.Time, head.Order, head.Id);
                Advance(cursor);
            }
            var truncated = queue.Count > 0;
            return new(PositionStatus.Available, boundary,
                [.. query.Streams.Select((stream, i) => new HistorySeries<TKey, SignalObservation>(stream, [.. items[i]], null))],
                truncated, 0, truncated ? tail : null)
            { MatchingRows = matching };
        }
        finally
        {
            foreach (var cursor in cursors)
            {
                if (keeping)
                {
                    SeriesCacheHits += cursor.Hits;
                }
                cursor.Dispose();
            }
        }
    }
}
