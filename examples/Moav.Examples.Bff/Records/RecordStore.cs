using System.Globalization;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using Moav.Contracts.History;
using Moav.Examples.Bff.Downstream;

namespace Moav.Examples.Bff.Records;

/// <summary>Where collection of one gateway resumes, and the receipt time of the newest stored occurrence.</summary>
public sealed record Checkpoint(HistoryPosition Position, DateTimeOffset? ReceivedThrough,
    DateTimeOffset? CheckFrom = null, bool Pending = true);

/// <summary>One local record, keyed by the upstream occurrence and the stream so that replays are harmless.</summary>
public sealed record LocalRecord(string Occurrence, ReadingDto Reading);

/// <summary>
/// The application's own SQLite database. Records, the checkpoint that covers them and any coverage gap are written in one
/// transaction. Reads need no upstream. Thread-safe: every call uses its own connection.
/// </summary>
public sealed class RecordStore
{
    // "MBFF": marks the database as this application's, so it never writes into anyone else's.
    private const long ApplicationId = 0x4D424646;

    private readonly string connectionString;

    public RecordStore(string path)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        var full = Path.GetFullPath(path);
        Directory.CreateDirectory(Path.GetDirectoryName(full)!);
        connectionString = new SqliteConnectionStringBuilder { DataSource = full }.ToString();

        using var db = Open();
        var owner = (long)Scalar(db, "PRAGMA application_id")!;
        if (owner != ApplicationId && (owner != 0 || (long)Scalar(db, "SELECT count(*) FROM sqlite_master")! != 0))
        {
            throw new InvalidOperationException($"'{full}' is not a database of this application. Configure Bff:DatabasePath to a file of its own.");
        }

        using var command = db.CreateCommand();
        command.CommandText = $"""
            PRAGMA journal_mode = WAL;
            PRAGMA application_id = {ApplicationId};
            CREATE TABLE IF NOT EXISTS records(
                id INTEGER PRIMARY KEY, gateway TEXT NOT NULL, occurrence TEXT NOT NULL, stream TEXT NOT NULL,
                value TEXT, unit TEXT, source_time TEXT, received_time TEXT NOT NULL, quality INTEGER NOT NULL,
                outside INTEGER NOT NULL, UNIQUE(gateway, occurrence, stream));
            CREATE TABLE IF NOT EXISTS checkpoints(
                gateway TEXT PRIMARY KEY, lineage TEXT NOT NULL, token TEXT NOT NULL, received_through TEXT);
            CREATE TABLE IF NOT EXISTS coverage(
                gateway TEXT PRIMARY KEY, check_from TEXT, pending INTEGER NOT NULL);
            CREATE TABLE IF NOT EXISTS gaps(
                gateway TEXT NOT NULL, reason TEXT NOT NULL, from_time TEXT NOT NULL, until_time TEXT, detected_at TEXT NOT NULL,
                PRIMARY KEY(gateway, reason, from_time));
            """;
        command.ExecuteNonQuery();
    }

    /// <summary>Fault injection seam: runs after everything was written and before the transaction commits.</summary>
    public Action? BeforeCommit { get; set; }

    public void Commit(string gateway, IReadOnlyList<LocalRecord> records, Checkpoint checkpoint, IReadOnlyList<CoverageGapDto> gaps)
    {
        ArgumentNullException.ThrowIfNull(records);
        ArgumentNullException.ThrowIfNull(checkpoint);
        ArgumentNullException.ThrowIfNull(gaps);
        using var db = Open();
        using var transaction = db.BeginTransaction();

        foreach (var (occurrence, reading) in records)
        {
            Execute(db, transaction, """
                INSERT OR IGNORE INTO records(gateway, occurrence, stream, value, unit, source_time, received_time, quality, outside)
                VALUES($gateway, $occurrence, $stream, $value, $unit, $source, $received, $quality, $outside)
                """,
                ("$gateway", gateway), ("$occurrence", occurrence), ("$stream", reading.Stream),
                ("$value", reading.Value?.GetRawText()), ("$unit", reading.Unit), ("$source", Text(reading.SourceTime)),
                ("$received", Text(reading.ReceivedTime)), ("$quality", (int)reading.Quality),
                ("$outside", reading.OutsideExpectedRange ? 1 : 0));
        }

        foreach (var gap in gaps)
        {
            Execute(db, transaction, """
                INSERT INTO gaps(gateway, reason, from_time, until_time, detected_at) VALUES($gateway, $reason, $from, $until, $detected)
                ON CONFLICT(gateway, reason, from_time) DO UPDATE SET until_time = excluded.until_time
                """,
                ("$gateway", gateway), ("$reason", gap.Reason), ("$from", Text(gap.From)), ("$until", Text(gap.Until)),
                ("$detected", Text(gap.DetectedAt)));
        }

        Execute(db, transaction, """
            INSERT INTO checkpoints(gateway, lineage, token, received_through) VALUES($gateway, $lineage, $token, $through)
            ON CONFLICT(gateway) DO UPDATE SET lineage = excluded.lineage, token = excluded.token, received_through = excluded.received_through
            """,
            ("$gateway", gateway), ("$lineage", checkpoint.Position.Lineage), ("$token", checkpoint.Position.Token),
            ("$through", Text(checkpoint.ReceivedThrough)));

        Execute(db, transaction, """
            INSERT OR REPLACE INTO coverage(gateway, check_from, pending) VALUES($gateway, $from, $pending)
            """, ("$gateway", gateway), ("$from", Text(checkpoint.CheckFrom)), ("$pending", checkpoint.Pending));

        BeforeCommit?.Invoke();
        transaction.Commit();
    }

    public Checkpoint? ReadCheckpoint(string gateway)
    {
        using var db = Open();
        using var command = Command(db, """
            SELECT lineage, token, received_through, check_from, COALESCE(pending, 1)
            FROM checkpoints LEFT JOIN coverage USING(gateway) WHERE gateway = $gateway
            """, ("$gateway", gateway));
        using var row = command.ExecuteReader();
        return row.Read() ? new(new(row.GetString(0), row.GetString(1)), row.IsDBNull(2) ? null : Time(row.GetString(2)),
            row.IsDBNull(3) ? null : Time(row.GetString(3)), row.GetBoolean(4)) : null;
    }

    /// <summary>Throws <see cref="SqliteException"/> when the database cannot be read.</summary>
    public void Probe()
    {
        using var db = Open();
        Scalar(db, "SELECT count(*) FROM (SELECT 1 FROM checkpoints LIMIT 1)");
    }

    public long Count(string gateway)
    {
        using var db = Open();
        using var command = Command(db, "SELECT count(*) FROM records WHERE gateway = $gateway", ("$gateway", gateway));
        return (long)command.ExecuteScalar()!;
    }

    /// <summary>Newest first.</summary>
    public IReadOnlyList<ReadingDto> Records(string gateway, string? stream, int limit)
    {
        using var db = Open();
        using var command = Command(db, """
            SELECT stream, value, unit, source_time, received_time, quality, outside FROM records
            WHERE gateway = $gateway AND ($stream IS NULL OR stream = $stream) ORDER BY id DESC LIMIT $limit
            """, ("$gateway", gateway), ("$stream", stream), ("$limit", limit));
        using var row = command.ExecuteReader();
        var records = new List<ReadingDto>();
        while (row.Read())
        {
            records.Add(new(
                row.GetString(0),
                row.IsDBNull(1) ? null : JsonElement.Parse(row.GetString(1)),
                row.IsDBNull(2) ? null : row.GetString(2),
                row.IsDBNull(3) ? null : Time(row.GetString(3)),
                Time(row.GetString(4)),
                (ReadingQuality)row.GetInt32(5),
                row.GetInt32(6) != 0));
        }

        return records;
    }

    /// <summary>What the records of one gateway cover. A recorded gap stays visible.</summary>
    public CollectionDto Collection(string gateway)
    {
        using var db = Open();
        using var transaction = db.BeginTransaction(deferred: true);
        using var command = Command(db, "SELECT reason, from_time, until_time, detected_at FROM gaps WHERE gateway = $gateway ORDER BY from_time", ("$gateway", gateway));
        command.Transaction = transaction;
        var gaps = new List<CoverageGapDto>();
        using (var row = command.ExecuteReader())
        {
            while (row.Read())
            {
                gaps.Add(new(row.GetString(0), Time(row.GetString(1)), row.IsDBNull(2) ? null : Time(row.GetString(2)), Time(row.GetString(3))));
            }
        }

        using var summary = Command(db, """
            SELECT (SELECT count(*) FROM records WHERE gateway = $gateway),
                   (SELECT pending FROM coverage WHERE gateway = $gateway)
            """, ("$gateway", gateway));
        summary.Transaction = transaction;
        using var rowSummary = summary.ExecuteReader();
        rowSummary.Read();
        var coverage = gaps.Count > 0 ? CollectionCoverage.Incomplete
            : rowSummary.IsDBNull(1) || rowSummary.GetBoolean(1) ? CollectionCoverage.Pending
            : CollectionCoverage.Complete;
        return new(gateway, coverage, rowSummary.GetInt64(0), gaps);
    }

    private SqliteConnection Open()
    {
        var db = new SqliteConnection(connectionString);
        db.Open();
        return db;
    }

    private static object? Scalar(SqliteConnection db, string sql)
    {
        using var command = Command(db, sql);
        return command.ExecuteScalar();
    }

    private static SqliteCommand Command(SqliteConnection db, string sql, params (string Name, object? Value)[] parameters)
    {
        var command = db.CreateCommand();
        command.CommandText = sql;
        foreach (var (name, value) in parameters)
        {
            command.Parameters.AddWithValue(name, value ?? DBNull.Value);
        }

        return command;
    }

    private static void Execute(SqliteConnection db, SqliteTransaction transaction, string sql, params (string Name, object? Value)[] parameters)
    {
        using var command = Command(db, sql, parameters);
        command.Transaction = transaction;
        command.ExecuteNonQuery();
    }

    private static string? Text(DateTimeOffset? time) => time?.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture);

    private static DateTimeOffset Time(string text) => DateTimeOffset.Parse(text, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind);
}
