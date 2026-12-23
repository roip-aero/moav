using System.Collections.Immutable;
using Microsoft.Data.Sqlite;
using Moav.Application.History.Models;

namespace Moav.Infrastructure.Sqlite;

public sealed partial class SqliteHistoryStore
{
    private static ReceiptInterval? Available(SqliteTransaction tx)
    {
        using var command = Prepare(tx, "SELECT (SELECT min(received) FROM reports),(SELECT max(received) FROM reports)");
        using var row = command.ExecuteReader();
        row.Read();
        return row.IsDBNull(0) ? null : new(Time(row.GetInt64(0)), Time(row.GetInt64(1) + 1));
    }

    public Task RecordLifecycleAsync(RecorderMarker marker, CancellationToken cancellationToken) =>
        WriteAsync(tx =>
        {
            if (!Enum.IsDefined(marker.Event) || marker.ReceiptTime.Offset != TimeSpan.Zero)
            {
                throw new ArgumentException("Invalid recorder marker.", nameof(marker));
            }
            long time = marker.ReceiptTime.UtcTicks;
            if (marker.Event != RecorderEvent.Started)
            {
                using var last = Prepare(tx, "SELECT gateway,event,received FROM recorder_markers ORDER BY id DESC LIMIT 1");
                using var row = last.ExecuteReader();
                if (!row.Read() || row.GetString(0) != marker.GatewaySessionId || (RecorderEvent)row.GetInt32(1) == RecorderEvent.Stopped || row.GetInt64(2) > time)
                {
                    throw new InvalidOperationException("No matching recorder start.");
                }
                if (row.GetInt64(2) < time)
                {
                    using var evidence = Query(tx, "INSERT INTO coverage VALUES($start,$end)", ("$start", row.GetInt64(2)), ("$end", time));
                    evidence.ExecuteNonQuery();
                }
            }
            using var insert = Query(tx, "INSERT INTO recorder_markers(gateway,event,received) VALUES($g,$e,$t)",
                ("$g", marker.GatewaySessionId), ("$e", (int)marker.Event), ("$t", time));
            return insert.ExecuteNonQuery();
        }, cancellationToken);

    public Task RecordLossAsync(RecordingGap gap, CancellationToken cancellationToken) =>
        WriteAsync(tx =>
        {
            using var insert = Query(tx, "INSERT INTO gaps VALUES($a,$b,$reason,$uncertain,$count,$provider)",
                ("$a", gap.Interval.From.UtcTicks), ("$b", gap.Interval.To.UtcTicks), ("$reason", gap.Reason),
                ("$uncertain", gap.Uncertain), ("$count", gap.LostCount), ("$provider", gap.ProviderId));
            return insert.ExecuteNonQuery();
        }, cancellationToken);

    public Task<HistoryCoverage> GetCoverageAsync(ReceiptInterval interval, CancellationToken cancellationToken) =>
        ReadAsync(tx =>
        {
            var gaps = ImmutableArray.CreateBuilder<RecordingGap>();
            var covered = ImmutableArray.CreateBuilder<ReceiptInterval>();
            var through = interval.From;
            using var losses = Query(tx, "SELECT start,end,reason,uncertain,lost_count,provider FROM gaps WHERE start<$b AND end>$a ORDER BY start",
                ("$a", interval.From.UtcTicks), ("$b", interval.To.UtcTicks));
            using (var row = losses.ExecuteReader())
            {
                while (row.Read())
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    gaps.Add(new(new(Time(row.GetInt64(0)), Time(row.GetInt64(1))), row.GetString(2), row.GetBoolean(3),
                        row.IsDBNull(4) ? null : row.GetInt64(4), Text(row, 5)));
                }
            }
            using var evidence = Query(tx, "SELECT start,end FROM coverage WHERE start<$b AND end>$a ORDER BY start",
                ("$a", interval.From.UtcTicks), ("$b", interval.To.UtcTicks));
            using (var row = evidence.ExecuteReader())
            {
                while (row.Read())
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var range = new ReceiptInterval(Time(row.GetInt64(0)), Time(row.GetInt64(1)));
                    covered.Add(range);
                    if (range.From <= through && range.To > through)
                    {
                        through = range.To;
                    }
                }
            }
            var status = gaps.Any(g => g.Uncertain) ? CoverageStatus.Unknown : gaps.Count > 0 ? CoverageStatus.Partial :
                through >= interval.To ? CoverageStatus.Complete : CoverageStatus.Unknown;
            return new HistoryCoverage(interval, status, Boundary(tx), Available(tx), gaps.ToImmutable(), covered.ToImmutable());
        }, cancellationToken);

    public Task<RetentionResult> ApplyRetentionAsync(RetentionRequest request, CancellationToken cancellationToken) =>
        WriteAsync(tx =>
        {
            ArgumentOutOfRangeException.ThrowIfLessThan(request.Limit, 1);
            ArgumentOutOfRangeException.ThrowIfGreaterThan(request.Limit, 10000);
            using var select = Query(tx, """
                CREATE TEMP TABLE expired AS SELECT position,received,provider FROM reports
                WHERE received<$before ORDER BY received,position LIMIT $limit
                """, ("$before", request.ReceivedBefore.UtcTicks), ("$limit", request.Limit));
            select.ExecuteNonQuery();
            using var loss = Query(tx, "INSERT INTO gaps SELECT received,received+1,$reason,0,1,provider FROM expired",
                ("$reason", request.UnderPressure ? "diskPressure" : "retention"));
            loss.ExecuteNonQuery();
            using var remove = Prepare(tx, "DELETE FROM reports WHERE position IN (SELECT position FROM expired)");
            int removed = remove.ExecuteNonQuery();
            if (removed > 0)
            {
                using var update = Query(tx, """
                    UPDATE storage SET expired_through=max(expired_through,(SELECT max(position) FROM expired)),
                        high=high+(high=(SELECT max(position) FROM expired)),retention_cutoff=$before
                    """, ("$before", request.ReceivedBefore.UtcTicks));
                update.ExecuteNonQuery();
            }
            using var more = Query(tx, "SELECT 1 FROM reports WHERE received<$before LIMIT 1", ("$before", request.ReceivedBefore.UtcTicks));
            using var free = Prepare(tx, "SELECT page_size*freelist_count FROM pragma_page_size,pragma_freelist_count");
            var wal = new FileInfo(path + "-wal");
            var accounting = new StorageAccounting(new FileInfo(path).Length, wal.Exists ? wal.Length : 0, (long)free.ExecuteScalar()!);
            return new RetentionResult(removed, more.ExecuteScalar() != null, Available(tx), accounting);
        }, cancellationToken);
}
