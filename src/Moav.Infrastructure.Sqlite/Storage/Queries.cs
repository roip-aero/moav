using Microsoft.Data.Sqlite;
using Moav.Application.History.Models;
using Moav.Contracts.Identity;
using Moav.Contracts.Observations;
using Moav.Contracts.Quality;
using Moav.Contracts.Subscriptions;

namespace Moav.Infrastructure.Sqlite;

public sealed partial class SqliteHistoryStore
{
    public Task<RawPage<StreamKey, SignalObservation>> QuerySignalsAsync(RawQuery<StreamKey> query, CancellationToken cancellationToken) =>
        ReadAsync(tx => Series(tx, query, k => (k.ProviderId, k.EntityId, k.Id), Signal, cancellationToken), cancellationToken);

    public Task<RawPage<ReportStreamKey, ReportObservation>> QueryReportsAsync(RawQuery<ReportStreamKey> query, CancellationToken cancellationToken) =>
        ReadAsync(tx => Series(tx, query, k => (k.ProviderId, k.EntityId, k.ReportId), Report, cancellationToken), cancellationToken);

    private enum Select { Count, Range, Previous, Omitted }

    private static RawPage<TKey, T> Series<TKey, T>(SqliteTransaction tx, RawQuery<TKey> query,
        Func<TKey, (string Provider, string? Entity, string Id)> key, Func<SqliteDataReader, T> decode, CancellationToken token) where TKey : notnull
    {
        query.Validate();
        var boundary = query.Boundary ?? Boundary(tx);
        var status = Resolve(tx, boundary, out var end);
        if (status != PositionStatus.Available)
        {
            return new(status, boundary, [], false, 0);
        }
        bool signal = typeof(TKey) == typeof(StreamKey);
        string alias = signal ? "s" : "r";
        string columns = signal ? SignalColumns : ReportColumns;
        var excluded = query.Excluded;
        if (query.QualityPolicy != QualityPolicy.AllObservations)
        {
            excluded |= ObservationFlags.Duplicate;
        }
        string quality = "";
        if (query.QualityPolicy == QualityPolicy.ValidMeasurements)
        {
            excluded |= ObservationFlags.OutOfOrder;
            quality = " AND r.validity=" + (int)Validity.Valid;
            if (signal)
            {
                quality += " AND s.availability=" + (int)Availability.Present;
            }
        }

        // Aggregates and receipt-time pages of many signals. Predecessors and other clocks keep one cursor per stream.
        if (signal && query.TimeBasis == HistoryClock.Received && !query.IncludePrevious && query.Streams.Length is > 1 and <= 256 &&
            Groups(tx, query.Streams, key, token) is { } groups)
        {
            // TKey is StreamKey here, so T is SignalObservation.
            return (RawPage<TKey, T>)(object)MergeSignals(tx, query, boundary, end, excluded, quality, groups, token);
        }

        // Which report streams carry a signal stream, and whether any declares its own source time.
        using var parents = signal ? Query(tx, """
            SELECT report,max(own_source) FROM streams
            WHERE provider=$provider AND signal=$id AND entity IS $entity GROUP BY report
            """, ("$provider", null), ("$entity", null), ("$id", null)) : null;

        // SQL fragments below are fixed by the adapter. All caller values are parameters.
        (string Sql, string? Report)? Statement((string Provider, string? Entity, string Id) stream, Select select)
        {
            string from, match, clock;
            string? report = null;
            if (!signal)
            {
                from = "reports r";
                match = "r.report=$id";
                clock = Clock("r.source");
            }
            else
            {
                parents!.Parameters["$provider"].Value = stream.Provider;
                parents.Parameters["$entity"].Value = (object?)stream.Entity ?? DBNull.Value;
                parents.Parameters["$id"].Value = stream.Id;
                var reports = 0;
                var ownSource = false;
                using (var row = parents.ExecuteReader())
                {
                    while (row.Read())
                    {
                        reports++;
                        report = row.GetString(0);
                        ownSource |= row.GetBoolean(1);
                    }
                }
                if (reports == 0)
                {
                    return null;
                }
                // Without own source times the parent's indexed column holds the same value.
                var bySource = query.TimeBasis == HistoryClock.Source && select != Select.Omitted;
                var index = bySource ? "report_source" : "report_received";
                from = $"reports r INDEXED BY {index} CROSS JOIN signals s ON s.position=r.position AND s.signal=$id";
                // Several reports, after a catalog moved a signal, cost a sort.
                match = reports == 1 ? "r.report=$report" :
                    "r.report IN (SELECT report FROM streams WHERE provider=$provider AND signal=$id AND entity IS $entity)";
                clock = Clock(ownSource ? "s.source" : "r.source");
            }
            string Clock(string source) => query.TimeBasis switch
            {
                HistoryClock.Source => source,
                HistoryClock.Received => "r.received",
                _ => $"coalesce({alias}.source,r.received)"
            };
            string filter = $"""
                FROM {from} JOIN identities i ON i.position=r.position
                WHERE r.provider=$provider AND r.entity IS $entity AND {match}
                AND r.position<=$end AND ({alias}.flags & $required)=$required AND ({alias}.flags & $excluded)=0{quality}
                """;
            string rows = $"SELECT {columns}, {clock}, {alias}.source {filter}";
            var lower = query.IncludePrevious ? "" : $" AND {clock}>=$from";
            var seek = query.After == null ? "" : $" AND ({clock},r.position,$id)>($ticks,$order,$lastId)";
            var sql = select switch
            {
                Select.Count => $"SELECT count(*) {filter} AND {clock}<$to{lower}",
                // $lower lets the index start at the page cursor; the row value alone would rescan earlier pages.
                Select.Range => $"{rows} AND {clock}>=$lower AND {clock}<$to{seek} ORDER BY {clock},r.position LIMIT $limit",
                Select.Previous => $"{rows} AND {clock}<$from ORDER BY {clock} DESC,r.position DESC LIMIT 1",
                _ => $"SELECT count(*) {filter} AND {alias}.source IS NULL AND r.received>=$from AND r.received<$to"
            };
            return (sql, report);
        }

        SqliteCommand Build(string sql) => Query(tx, sql, ("$provider", null), ("$entity", null), ("$id", null), ("$report", null),
            ("$end", end), ("$required", (int)query.Required), ("$excluded", (int)excluded), ("$from", query.From.UtcTicks),
            ("$to", query.To.UtcTicks), ("$lower", Math.Max(query.From.UtcTicks, query.After?.Ticks ?? 0)),
            ("$limit", query.Limit + 1), ("$ticks", query.After?.Ticks), ("$order", query.After?.Order), ("$lastId", query.After?.Id));

        static SqliteCommand Bound(SqliteCommand command, (string Provider, string? Entity, string Id) stream, string? report)
        {
            command.Parameters["$provider"].Value = stream.Provider;
            command.Parameters["$entity"].Value = (object?)stream.Entity ?? DBNull.Value;
            command.Parameters["$id"].Value = stream.Id;
            command.Parameters["$report"].Value = (object?)report ?? DBNull.Value;
            return command;
        }

        // Streams sharing a statement shape share one prepared command.
        var commands = new Dictionary<string, SqliteCommand>(StringComparer.Ordinal);
        SqliteCommand? Shared((string Provider, string? Entity, string Id) stream, Select select)
        {
            if (Statement(stream, select) is not { } statement)
            {
                return null;
            }
            if (!commands.TryGetValue(statement.Sql, out var command))
            {
                commands.Add(statement.Sql, command = Build(statement.Sql));
            }
            return Bound(command, stream, statement.Report);
        }

        try
        {
            // Immutable rows below the pinned high-water mark can only disappear.
            // Count without decoding payloads or retaining a transaction across pages.
            long? matching = null;
            if (query.CountMatches)
            {
                matching = 0;
                foreach (var stream in query.Streams)
                {
                    token.ThrowIfCancellationRequested();
                    if (Shared(key(stream), Select.Count) is { } count)
                    {
                        matching += (long)count.ExecuteScalar()!;
                    }
                }
            }
            // Keep one indexed cursor per stream for bounded receipt-time pages. Only
            // decode winners, avoiding repeated materialization of discarded prefixes.
            // Larger requests use the single-cursor path to bound statement memory.
            if (query.TimeBasis == HistoryClock.Received && !query.IncludePrevious && query.Streams.Length is > 1 and <= 256)
            {
                // MergeReceived decodes only the winners, in global order.
                HistoryKey? tail = null;
                T Record(SqliteDataReader row)
                {
                    tail = new(row.GetInt64(row.FieldCount - 2), row.GetInt64(0), row.GetString(3));
                    return decode(row);
                }
                SqliteCommand? Own(TKey stream) => Statement(key(stream), Select.Range) is { } statement
                    ? Bound(Build(statement.Sql), key(stream), statement.Report)
                    : null;
                var merged = MergeReceived(query, boundary, key, Record, Own, token);
                return merged with { Next = merged.Truncated ? tail : null, MatchingRows = matching };
            }

            // Merge sorted stream prefixes, keeping at most one page plus a truncation sentinel.
            var matches = new SortedSet<(long Time, long Order, string Id, TKey Key, HistoryItem<T> Item)>(
                Comparer<(long Time, long Order, string Id, TKey Key, HistoryItem<T> Item)>.Create((a, b) =>
                {
                    int comparison = a.Time.CompareTo(b.Time);
                    if (comparison == 0)
                    {
                        comparison = a.Order.CompareTo(b.Order);
                    }
                    return comparison == 0 ? StringComparer.Ordinal.Compare(a.Id, b.Id) : comparison;
                }));
            int missing = 0;
            foreach (var stream in query.Streams)
            {
                token.ThrowIfCancellationRequested();
                var identity = key(stream);
                if (query.TimeBasis == HistoryClock.Source && Shared(identity, Select.Omitted) is { } omitted)
                {
                    missing = checked(missing + Convert.ToInt32(omitted.ExecuteScalar(), System.Globalization.CultureInfo.InvariantCulture));
                }
                foreach (var select in new[] { Select.Previous, Select.Range })
                {
                    if (select == Select.Previous && !query.IncludePrevious || Shared(identity, select) is not { } command)
                    {
                        continue;
                    }
                    using var row = command.ExecuteReader();
                    while (row.Read())
                    {
                        token.ThrowIfCancellationRequested();
                        long ticks = row.GetInt64(row.FieldCount - 2);
                        long order = row.GetInt64(0);
                        // Seek after selecting the true predecessor, never substitute an older row.
                        if (select == Select.Previous && query.After != null && !query.After.Precedes(ticks, order, identity.Id))
                        {
                            continue;
                        }
                        bool fallback = query.TimeBasis == HistoryClock.Effective && row.IsDBNull(row.FieldCount - 1);
                        matches.Add((ticks, order, identity.Id, stream, new(decode(row), Position(boundary.Lineage, order), Time(ticks), fallback)));
                        if (matches.Count > query.Limit + 1)
                        {
                            var last = matches.Max;
                            matches.Remove(last);
                            if ((last.Time, last.Order, last.Id) == (ticks, order, identity.Id))
                            {
                                break;
                            }
                        }
                    }
                }
            }
            var lookup = matches.Take(query.Limit).ToLookup(x => x.Key, x => x.Item);
            var series = query.Streams.Select(k => new HistorySeries<TKey, T>(k, [.. lookup[k].Where(x => x.Timestamp >= query.From)],
                lookup[k].FirstOrDefault(x => x.Timestamp < query.From)));
            HistoryKey? next = null;
            if (matches.Count > query.Limit)
            {
                var tail = matches.ElementAt(query.Limit - 1);
                next = new(tail.Time, tail.Order, tail.Id);
            }
            return new(status, boundary, [.. series], next != null, missing, next) { MatchingRows = matching };
        }
        finally
        {
            foreach (var command in commands.Values)
            {
                command.Dispose();
            }
        }
    }
}
