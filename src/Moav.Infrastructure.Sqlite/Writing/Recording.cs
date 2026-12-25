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
                    using var evidence = Query(tx, """
                        UPDATE coverage SET end=$end WHERE rowid=(SELECT max(rowid) FROM coverage) AND end=$start;
                        INSERT INTO coverage SELECT $start,$end WHERE changes()=0;
                        """, ("$start", row.GetInt64(2)), ("$end", time));
                    evidence.ExecuteNonQuery();
                }
            }
            using var insert = Query(tx, "INSERT INTO recorder_markers(gateway,event,received) VALUES($g,$e,$t)",
                ("$g", marker.GatewaySessionId), ("$e", (int)marker.Event), ("$t", time));
            return insert.ExecuteNonQuery();
        }, cancellationToken, lifecycle: marker.Event);

    private static void CompactGaps(SqliteTransaction tx)
    {
        // Coalesce adjacent retention batches without bridging untouched intervals.
        // When detail exceeds the window, retain a conservative uncertainty envelope.
        using var compact = tx.Connection!.CreateCommand();
        compact.Transaction = tx;
        compact.CommandText = """
            CREATE TEMP TABLE merged AS
            WITH ordered AS (
                SELECT *, max(end) OVER (PARTITION BY reason,provider ORDER BY start,end,rowid
                    ROWS BETWEEN UNBOUNDED PRECEDING AND 1 PRECEDING) AS prior
                FROM gaps WHERE reason IN ('retention','diskPressure') AND uncertain=0
            ), grouped AS (
                SELECT *, sum(prior IS NULL OR start>prior) OVER (PARTITION BY reason,provider ORDER BY start,end) AS grp
                FROM ordered
            )
            SELECT min(start) AS start,max(end) AS end,reason,0 AS uncertain,sum(lost_count) AS lost_count,provider
            FROM grouped GROUP BY reason,provider,grp;
            DELETE FROM gaps WHERE reason IN ('retention','diskPressure') AND uncertain=0;
            INSERT INTO gaps SELECT * FROM merged;
            CREATE TEMP TABLE old_gaps AS SELECT rowid AS id,start,end FROM gaps ORDER BY end DESC LIMIT -1 OFFSET 1023;
            DELETE FROM gaps WHERE rowid IN (SELECT id FROM old_gaps);
            INSERT INTO gaps SELECT min(start),max(end),'compacted',1,NULL,NULL FROM old_gaps HAVING count(*)>0;
            """;
        compact.ExecuteNonQuery();
    }

    public Task RecordLossAsync(RecordingGap gap, CancellationToken cancellationToken) =>
        WriteAsync(tx => InsertGap(tx, gap), cancellationToken);

    private static int InsertGap(SqliteTransaction tx, RecordingGap gap)
    {
        using var insert = Query(tx, "INSERT INTO gaps VALUES($a,$b,$reason,$uncertain,$count,$provider)",
            ("$a", gap.Interval.From.UtcTicks), ("$b", gap.Interval.To.UtcTicks), ("$reason", gap.Reason),
            ("$uncertain", gap.Uncertain), ("$count", gap.LostCount), ("$provider", gap.ProviderId));
        return insert.ExecuteNonQuery();
    }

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
}
