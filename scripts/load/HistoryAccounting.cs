using Microsoft.Data.Sqlite;
using Moav.Application.History.Models;

namespace Moav.Load;

/// <summary>
/// What the stopped database says about the reports one gateway session accepted. <c>Missing</c> (accepted sequence numbers
/// with no stored report, expired ones excluded) is the sum of <c>Accounted</c> (a gap row counts them), <c>Uncounted</c>
/// (no gap row, outside recorded coverage, so history answers "unknown"), <c>Unknown</c> (under a compacted or uncertain gap
/// row, which counts nothing) and <c>Undisclosed</c> (history claims them as complete).
/// </summary>
internal sealed record Holes(long Reports, long Missing, long Accounted, long Uncounted, long Unknown, long Undisclosed,
    long GapRows, long IngestionCounted, bool CleanStop, DateTimeOffset? CoverageEnd);

/// <summary>
/// Ingestion sequences are contiguous, so every break in the stored ones is an exact number of missing reports. Each break,
/// the tail after the last stored report included, must be counted by gap rows or lie outside recorded coverage.
/// </summary>
internal static class HistoryAccounting
{
    /// <summary>
    /// Receipt times of the lost reports are not stored. Where counting stops, coverage may therefore reach this far past the
    /// last counted loss (or the stored report before the break): the first uncounted report was received then.
    /// </summary>
    public static readonly TimeSpan Tolerance = TimeSpan.FromMilliseconds(250);

    /// <param name="path">The history database of a stopped gateway.</param>
    /// <param name="lastSequence">The last ingestion sequence the session assigned.</param>
    /// <param name="excludedGateway">The session whose reports were seeded by the harness.</param>
    public static Holes Read(string path, long lastSequence, string excludedGateway = "gw-seed")
    {
        using var db = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = path, Pooling = false }.ToString());
        db.Open();

        // Retention removes the oldest reports and records that itself: the break before the first stored report is expiry.
        var expired = Scalar(db, "SELECT retention_generation FROM storage") > 0;
        var losses = new List<(long Start, long Count)>();
        var unknown = new List<(long Start, long End)>();
        long gapRows = 0, ingestion = 0;
        using (var command = db.CreateCommand())
        {
            command.CommandText = "SELECT start,end,reason,uncertain,lost_count FROM gaps WHERE reason NOT IN ('retention','diskPressure') ORDER BY start";
            using var row = command.ExecuteReader();
            while (row.Read())
            {
                var reason = row.GetString(2);
                if (reason == "ingestionOverflow")
                {
                    // Lost before a sequence was assigned: counted apart from the breaks.
                    gapRows++;
                    ingestion += row.IsDBNull(4) ? 0 : row.GetInt64(4);
                }
                else if (reason != "compacted" && !row.IsDBNull(4))
                {
                    gapRows++;
                    losses.Add((row.GetInt64(0), row.GetInt64(4)));
                }
                else if (row.GetBoolean(3))
                {
                    unknown.Add((row.GetInt64(0), row.GetInt64(1)));
                }
            }
        }

        var coverage = new List<(long Start, long End)>();
        using (var command = db.CreateCommand())
        {
            command.CommandText = "SELECT start,end FROM coverage ORDER BY start";
            using var row = command.ExecuteReader();
            while (row.Read())
            {
                coverage.Add((row.GetInt64(0), row.GetInt64(1)));
            }
        }

        long reports = 0, missing = 0, accounted = 0, uncounted = 0, unknownCount = 0, undisclosed = 0;
        long previousSequence = 0, previousReceived = 0;
        var next = 0;
        void Break(long count, long after, long before)
        {
            missing += count;
            while (next < losses.Count && losses[next].Start < after)
            {
                next++;
            }

            long counted = 0, first = 0, last = after;
            while (counted < count && next < losses.Count && losses[next].Start <= before)
            {
                var (start, size) = losses[next++];
                first = counted == 0 ? start : first;
                last = start;
                counted += Math.Min(size, count - counted);
            }

            accounted += counted;
            var rest = count - counted;
            if (rest == 0)
            {
                return;
            }

            long? claimed = null;
            foreach (var (start, end) in coverage)
            {
                if (start <= before && end > after)
                {
                    claimed = Math.Max(claimed ?? 0, Math.Min(end, before));
                }
            }

            if (claimed is not { } through || (through < before && through - last <= Tolerance.Ticks))
            {
                uncounted += rest;
            }
            else if (unknown.Any(u => u.Start <= after + Tolerance.Ticks && u.End >= (counted > 0 ? first : through) - Tolerance.Ticks))
            {
                unknownCount += rest;
            }
            else
            {
                undisclosed += rest;
            }
        }

        using (var command = db.CreateCommand())
        {
            command.CommandText = "SELECT sequence,received FROM reports WHERE gateway<>$excluded ORDER BY sequence";
            command.Parameters.AddWithValue("$excluded", excludedGateway);
            using var row = command.ExecuteReader();
            while (row.Read())
            {
                var (sequence, received) = (row.GetInt64(0), row.GetInt64(1));
                if (sequence > previousSequence + 1 && !(expired && reports == 0))
                {
                    Break(sequence - previousSequence - 1, previousReceived, received);
                }

                reports++;
                (previousSequence, previousReceived) = (sequence, received);
            }
        }

        if (lastSequence > previousSequence)
        {
            Break(lastSequence - previousSequence, previousReceived, long.MaxValue);
        }

        var cleanStop = Scalar(db, "SELECT count(*) FROM recorder_markers WHERE gateway<>$excluded AND event=$stopped",
            ("$excluded", excludedGateway), ("$stopped", (int)RecorderEvent.Stopped)) > 0;
        DateTimeOffset? coverageEnd = coverage.Count == 0 ? null : new(coverage.Max(c => c.End), TimeSpan.Zero);
        return new(reports, missing, accounted, uncounted, unknownCount, undisclosed, gapRows, ingestion, cleanStop, coverageEnd);
    }

    private static long Scalar(SqliteConnection db, string sql, params (string Name, object Value)[] parameters)
    {
        using var command = db.CreateCommand();
        command.CommandText = sql;
        foreach (var (name, value) in parameters)
        {
            command.Parameters.AddWithValue(name, value);
        }

        return (long)command.ExecuteScalar()!;
    }
}
