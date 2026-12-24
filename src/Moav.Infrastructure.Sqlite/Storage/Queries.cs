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
        string table = signal ? "signals s JOIN reports r USING(position)" : "reports r";
        string clock = query.TimeBasis switch
        {
            HistoryClock.Source => alias + ".source",
            HistoryClock.Received => alias + ".received",
            _ => "coalesce(" + alias + ".source," + alias + ".received)"
        };
        var excluded = query.Excluded;
        if (query.QualityPolicy != QualityPolicy.AllObservations)
        {
            excluded |= ObservationFlags.Duplicate;
        }
        // SQL fragments below are fixed by the adapter. All caller values are parameters.
        string filter = $"""
            FROM {table} JOIN identities i USING(position)
            WHERE {alias}.provider=$provider AND {alias}.entity IS $entity AND {(signal ? "s.signal" : "r.report")}=$id
            AND {alias}.position<=$end AND ({alias}.flags & $required)=$required AND ({alias}.flags & $excluded)=0
            """;
        if (query.QualityPolicy == QualityPolicy.ValidMeasurements)
        {
            excluded |= ObservationFlags.OutOfOrder;
            filter += " AND r.validity=" + (int)Validity.Valid;
            if (signal)
            {
                filter += " AND s.availability=" + (int)Availability.Present;
            }
        }
        SqliteCommand Build(string sql) => Query(tx, sql, ("$provider", null), ("$entity", null), ("$id", null), ("$end", end),
            ("$required", (int)query.Required), ("$excluded", (int)excluded), ("$from", query.From.UtcTicks), ("$to", query.To.UtcTicks), ("$limit", query.Limit + 1));
        string select = $"SELECT {columns}, {clock}, {alias}.source {filter}";
        string rangeSql = $"{select} AND {clock}>=$from AND {clock}<$to ORDER BY {clock},{alias}.position LIMIT $limit";
        // Keep one indexed cursor per stream for bounded receipt-time pages. Only
        // decode winners, avoiding repeated materialization of discarded prefixes.
        // Larger requests use the single-cursor path to bound statement memory.
        if (query.TimeBasis == HistoryClock.Received && !query.IncludePrevious && query.Streams.Length is > 1 and <= 256)
        {
            return MergeReceived(query, boundary, key, decode, () => Build(rangeSql), token);
        }
        using var range = Build(rangeSql);
        using var previous = query.IncludePrevious ? Build($"{select} AND {clock}<$from ORDER BY {clock} DESC,{alias}.position DESC LIMIT 1") : null;
        using var omitted = query.TimeBasis == HistoryClock.Source ?
            Build($"SELECT count(*) {filter} AND {alias}.source IS NULL AND {alias}.received>=$from AND {alias}.received<$to") : null;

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
            var (provider, entity, id) = key(stream);
            foreach (var command in new[] { omitted, previous, range })
            {
                if (command == null)
                {
                    continue;
                }
                command.Parameters[0].Value = provider;
                command.Parameters[1].Value = (object?)entity ?? DBNull.Value;
                command.Parameters[2].Value = id;
                if (command == omitted)
                {
                    missing = checked(missing + Convert.ToInt32(command.ExecuteScalar(), System.Globalization.CultureInfo.InvariantCulture));
                    continue;
                }
                using var row = command.ExecuteReader();
                while (row.Read())
                {
                    token.ThrowIfCancellationRequested();
                    long ticks = row.GetInt64(row.FieldCount - 2);
                    long order = row.GetInt64(0);
                    bool fallback = query.TimeBasis == HistoryClock.Effective && row.IsDBNull(row.FieldCount - 1);
                    matches.Add((ticks, order, id, stream, new(decode(row), Position(boundary.Lineage, order), Time(ticks), fallback)));
                    if (matches.Count > query.Limit + 1)
                    {
                        var last = matches.Max;
                        matches.Remove(last);
                        if ((last.Time, last.Order, last.Id) == (ticks, order, id))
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
        return new(status, boundary, [.. series], matches.Count > query.Limit, missing);
    }
}

