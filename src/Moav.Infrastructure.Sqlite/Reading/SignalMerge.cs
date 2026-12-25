using System.Collections.Immutable;
using System.Text;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using Moav.Application.History.Models;
using Moav.Contracts.Observations;
using Moav.Contracts.Quality;

namespace Moav.Infrastructure.Sqlite;

public sealed partial class SqliteHistoryStore
{
    /// <summary>Requested signals of one origin that one report stream carries, each with its request index.</summary>
    private sealed record SignalGroup(string Provider, string? Entity, string Report, List<(string Id, int Stream)> Signals);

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
        return [.. groups.Values];
    }

    /// <summary>
    /// One index walk over a report stream, yielding its requested signals in (receipt, position, signal ID) order.
    /// The statement returns a signal's slot in the group, and fields of the report are decoded once per report.
    /// </summary>
    private sealed class SignalCursor(SignalGroup group, SqliteDataReader row, HistoryKey? after) : IDisposable
    {
        private readonly List<(int Slot, SignalObservation Observation)> occurrence = [];
        private readonly Comparison<(int Slot, SignalObservation Observation)> byId =
            (a, b) => StringComparer.Ordinal.Compare(group.Signals[a.Slot].Id, group.Signals[b.Slot].Id);
        private int next;
        private bool more = row.Read();

        public long Time { get; private set; }
        public long Order { get; private set; }
        public SignalObservation Current => occurrence[next - 1].Observation;
        public int Stream => group.Signals[occurrence[next - 1].Slot].Stream;

        public bool MoveNext()
        {
            while (next == occurrence.Count)
            {
                if (!more)
                {
                    return false;
                }
                Load();
            }
            next++;
            return true;
        }

        private void Load()
        {
            occurrence.Clear();
            next = 0;
            Order = row.GetInt64(0);
            Time = row.GetInt64(1);
            string reference = row.GetString(2), revision = row.GetString(3), gateway = row.GetString(4);
            long sequence = row.GetInt64(5);
            var validity = (Validity)row.GetInt32(6);
            do
            {
                var slot = row.GetInt32(7);
                var id = group.Signals[slot].Id;
                if (after == null || after.Precedes(Time, Order, id))
                {
                    occurrence.Add((slot, new(group.Provider, group.Entity, id, group.Report, reference, revision, gateway, sequence,
                        Source(row, 8), SqliteHistoryStore.Time(row.GetInt64(9)), SqliteHistoryStore.Time(row.GetInt64(10)),
                        row.IsDBNull(11) ? null : JsonElement.Parse(row.GetString(11)),
                        (Availability)row.GetInt32(12), validity, (ObservationFlags)row.GetInt32(13))));
                }
                more = row.Read();
            }
            while (more && row.GetInt64(0) == Order);
            // Children are stored in declaration order, pages are ordered by signal ID.
            occurrence.Sort(byId);
        }

        public void Dispose() => row.Dispose();
    }

    /// <summary>
    /// A receipt-time page without predecessors. Streams sharing a report cost one statement instead of one each.
    /// </summary>
    private static RawPage<TKey, SignalObservation> MergeSignals<TKey>(SqliteTransaction tx, RawQuery<TKey> query,
        StoragePosition boundary, long end, ObservationFlags excluded, string quality, List<SignalGroup> groups,
        CancellationToken token) where TKey : notnull
    {
        var items = query.Streams.Select(_ => new List<HistoryItem<SignalObservation>>()).ToArray();
        var queue = new PriorityQueue<SignalCursor, (long Time, long Order, string Id)>(Comparer<(long Time, long Order, string Id)>.Create(
            (a, b) => (a.Time, a.Order).CompareTo((b.Time, b.Order)) is var result && result != 0
                ? result : StringComparer.Ordinal.Compare(a.Id, b.Id)));
        var commands = new List<SqliteCommand>();
        var cursors = new List<SignalCursor>();
        long? matching = query.CountMatches ? 0 : null;

        void Advance(SignalCursor cursor)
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
                var args = new List<(string Name, object? Value)>
                {
                    ("$provider", group.Provider), ("$entity", group.Entity), ("$report", group.Report), ("$end", end),
                    ("$required", (int)query.Required), ("$excluded", (int)excluded), ("$to", query.To.UtcTicks),
                };
                var names = new StringBuilder();
                var slots = new StringBuilder("CASE s.signal");
                for (var i = 0; i < group.Signals.Count; i++)
                {
                    args.Add(($"$s{i}", group.Signals[i].Id));
                    names.Append(i == 0 ? "" : ",").Append("$s").Append(i);
                    slots.Append(System.Globalization.CultureInfo.InvariantCulture, $" WHEN $s{i} THEN {i}");
                }
                slots.Append(" END");
                // +s.signal keeps one primary-key range per report rather than one index seek per requested signal.
                // Only fixed fragments and parameter names are interpolated. All caller values are parameters.
                string filter = $"""
                    FROM reports r INDEXED BY report_received
                    CROSS JOIN identities i ON i.position=r.position
                    CROSS JOIN signals s ON s.position=r.position AND +s.signal IN ({names})
                    WHERE r.provider=$provider AND r.entity IS $entity AND r.report=$report AND r.position<=$end
                    AND (s.flags & $required)=$required AND (s.flags & $excluded)=0{quality}
                    AND r.received<$to AND r.received>=$lower
                    """;
                if (matching != null)
                {
                    using var count = Query(tx, $"SELECT count(*) {filter}", [.. args, ("$lower", query.From.UtcTicks)]);
                    matching += (long)count.ExecuteScalar()!;
                }
                var seek = query.After == null ? "" : " AND (r.received,r.position)>=($ticks,$order)";
                var command = Query(tx, $"""
                    SELECT r.position,r.received,i.ref,r.revision,r.gateway,r.sequence,r.validity,{slots},
                    s.source,s.received,s.effective,s.value,s.availability,s.flags
                    {filter}{seek} ORDER BY r.received,r.position
                    """,
                    [.. args, ("$lower", Math.Max(query.From.UtcTicks, query.After?.Ticks ?? 0)),
                        ("$ticks", query.After?.Ticks), ("$order", query.After?.Order)]);
                commands.Add(command);
                var cursor = new SignalCursor(group, command.ExecuteReader(), query.After);
                cursors.Add(cursor);
                Advance(cursor);
            }

            HistoryKey? tail = null;
            for (var n = 0; n < query.Limit && queue.TryDequeue(out var cursor, out var head); n++)
            {
                items[cursor.Stream].Add(new(cursor.Current, Position(boundary.Lineage, head.Order), Time(head.Time), false));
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
                cursor.Dispose();
            }
            foreach (var command in commands)
            {
                command.Dispose();
            }
        }
    }
}
