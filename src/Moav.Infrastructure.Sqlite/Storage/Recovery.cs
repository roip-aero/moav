using System.Globalization;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using Moav.Application.History.Models;
using Moav.Contracts.Observations;
using Moav.Contracts.Quality;

namespace Moav.Infrastructure.Sqlite;

public sealed partial class SqliteHistoryStore
{
    internal Task<T> ReadAsync<T>(Func<SqliteTransaction, T> read, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var db = RentReader();
        var reusable = false;
        try
        {
            using var tx = db.BeginTransaction(deferred: true);
            using var registration = token.Register(() => SQLitePCL.raw.sqlite3_interrupt(db.Handle));
            token.ThrowIfCancellationRequested();
            var result = read(tx);
            token.ThrowIfCancellationRequested();
            reusable = true;
            return Task.FromResult(result);
        }
        catch (SqliteException ex) when (ex.SqliteErrorCode == SQLitePCL.raw.SQLITE_INTERRUPT && token.IsCancellationRequested)
        {
            throw new OperationCanceledException("History read interrupted.", ex, token);
        }
        finally
        {
            // The transaction and interrupt registration are gone, so an idle reader holds no snapshot.
            ReturnReader(db, reusable);
        }
    }

    private static PositionStatus Resolve(SqliteTransaction tx, StoragePosition position, out long order)
    {
        var current = Boundary(tx);
        order = 0;
        if (position.Lineage != current.Lineage)
        {
            return PositionStatus.Foreign;
        }
        if (!long.TryParse(position.Token, NumberStyles.None, CultureInfo.InvariantCulture, out order) ||
            order > long.Parse(current.Token, CultureInfo.InvariantCulture) || Position(current.Lineage, order) != position)
        {
            return PositionStatus.Invalid;
        }
        using var command = Prepare(tx, "SELECT expired_through FROM storage");
        return order <= (long)command.ExecuteScalar()! ? PositionStatus.Expired : PositionStatus.Available;
    }

    private static DateTimeOffset Time(long ticks) => new(ticks, TimeSpan.Zero);
    private static string? Text(SqliteDataReader row, int i) => row.IsDBNull(i) ? null : row.GetString(i);
    private static DateTimeOffset? Source(SqliteDataReader row, int i) => row.IsDBNull(i) ? null : Time(row.GetInt64(i));

    private const string ReportColumns = """
        r.position,r.provider,r.entity,r.report,r.revision,r.schema_version,r.source_session,r.observation,
        r.gateway,r.sequence,r.source,r.received,r.payload,r.validity,r.flags,r.generation,i.ref
        """;

    private static ReportObservation Report(SqliteDataReader row) => new(row.GetString(1), Text(row, 2), row.GetString(3),
        row.GetString(4), row.GetInt32(5), Text(row, 6), Text(row, 7), row.GetString(8), row.GetInt64(9), row.GetString(16),
        Source(row, 10), Time(row.GetInt64(11)), JsonElement.Parse(row.GetString(12)), (Validity)row.GetInt32(13), (ObservationFlags)row.GetInt32(14));

    private const string SignalColumns = """
        s.position,s.provider,s.entity,s.signal,r.report,i.ref,r.revision,r.gateway,r.sequence,
        s.source,s.received,s.effective,s.value,s.availability,r.validity,s.flags
        """;

    private static SignalObservation Signal(SqliteDataReader row) => new(row.GetString(1), Text(row, 2), row.GetString(3),
        row.GetString(4), row.GetString(5), row.GetString(6), row.GetString(7), row.GetInt64(8), Source(row, 9),
        Time(row.GetInt64(10)), Time(row.GetInt64(11)), row.IsDBNull(12) ? null : JsonElement.Parse(row.GetString(12)),
        (Availability)row.GetInt32(13), (Validity)row.GetInt32(14), (ObservationFlags)row.GetInt32(15));

    public Task<RecoveryPage> RecoverAsync(RecoveryRequest request, CancellationToken cancellationToken) =>
        ReadAsync(tx =>
        {
            ArgumentOutOfRangeException.ThrowIfLessThan(request.Limit, 1);
            ArgumentOutOfRangeException.ThrowIfGreaterThan(request.Limit, 10000);
            var status = Resolve(tx, request.Through, out var end);
            long start = 0;
            if (status == PositionStatus.Available && request.After != null)
            {
                status = Resolve(tx, request.After, out start);
                if (status == PositionStatus.Available && start > end)
                {
                    status = PositionStatus.Invalid;
                }
            }
            if (status != PositionStatus.Available)
            {
                return new RecoveryPage(status, request.Through, [], false);
            }
            return Load(tx, request.Through, start, end, request.Limit, cancellationToken);
        }, cancellationToken);

    private static RecoveryPage Load(SqliteTransaction tx, StoragePosition through, long start, long end, int limit, CancellationToken token)
    {
        using var reports = Query(tx, $"""
            SELECT {ReportColumns},
                512 + octet_length(r.payload) + coalesce((SELECT sum(512 + coalesce(octet_length(value),0)
                    + octet_length(signal) + octet_length(i.ref) + octet_length(r.gateway) + octet_length(r.revision)
                    + octet_length(provider) + coalesce(octet_length(entity),0) + octet_length(r.report))
                    FROM signals WHERE position=r.position),0)
            FROM reports r JOIN identities i USING(position)
            WHERE r.position>$start AND r.position<=$end ORDER BY r.position LIMIT $limit
            """, ("$start", start), ("$end", end), ("$limit", limit + 1));
        using var children = Prepare(tx, $"""
            SELECT {SignalColumns} FROM signals s JOIN reports r USING(position) JOIN identities i USING(position)
            WHERE s.position=$p ORDER BY s.ordinal
            """, "$p");
        // Estimate UTF-8 payload and repeated child fields before decoding. Always admit
        // one whole occurrence so an oversized row cannot stall replay.
        long remaining = 4 * 1024 * 1024;
        var items = new List<CommittedOccurrence>();
        using var row = reports.ExecuteReader();
        while (row.Read())
        {
            token.ThrowIfCancellationRequested();
            remaining -= row.GetInt64(17);
            if (items.Count == limit || (items.Count > 0 && remaining < 0))
            {
                return new(PositionStatus.Available, through, [.. items], true);
            }
            long order = row.GetInt64(0);
            Bind(children, order);
            using var child = children.ExecuteReader();
            var signals = new List<SignalObservation>();
            while (child.Read())
            {
                signals.Add(Signal(child));
            }
            items.Add(new(Position(through.Lineage, order), new(Report(row), signals, row.IsDBNull(15) ? null : row.GetInt64(15))));
        }
        return new(PositionStatus.Available, through, [.. items], false);
    }

    public Task SetPendingAsync(string observationRef, bool pending, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (pending)
        {
            this.pending.TryAdd(observationRef, 0);
        }
        else
        {
            this.pending.TryRemove(observationRef, out _);
        }
        return Task.CompletedTask;
    }

    public Task<ParentResult> LookupParentAsync(string observationRef, CancellationToken cancellationToken) =>
        ReadAsync(tx =>
        {
            using var lookup = Query(tx, "SELECT position FROM identities WHERE ref=$ref", ("$ref", observationRef));
            if (lookup.ExecuteScalar() is not long order)
            {
                return new ParentResult(pending.ContainsKey(observationRef) ? ParentStatus.Pending : ParentStatus.Unknown);
            }
            var item = Load(tx, Boundary(tx), order - 1, order, 1, cancellationToken).Items.SingleOrDefault();
            return new ParentResult(item == null ? ParentStatus.Expired : ParentStatus.Committed, item);
        }, cancellationToken);
}
