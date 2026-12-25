using Microsoft.Data.Sqlite;

namespace Moav.Infrastructure.Sqlite;

public sealed partial class SqliteHistoryStore
{
    private static void Migrate(SqliteConnection db)
    {
        using var command = db.CreateCommand();
        command.CommandText = "PRAGMA user_version";
        if ((long)command.ExecuteScalar()! is < 0 or > 3)
        {
            throw new NotSupportedException("Unsupported history schema.");
        }
        // On new files, smaller leaves limit write amplification when one
        // transaction appends to thousands of distinct stream indexes.
        command.CommandText = "PRAGMA page_size=1024";
        command.ExecuteNonQuery();
        command.CommandText = "PRAGMA journal_mode=WAL";
        if (command.ExecuteScalar() is not "wal")
        {
            throw new InvalidOperationException("History requires write-ahead logging.");
        }

        using var tx = db.BeginTransaction();
        command.Transaction = tx;
        command.CommandText = "PRAGMA user_version";
        switch ((long)command.ExecuteScalar()!)
        {
            case 0:
                command.CommandText = InitialSchema;
                command.Parameters.AddWithValue("$lineage", Guid.NewGuid().ToString("N"));
                command.ExecuteNonQuery();
                goto case 1;
            case 1:
                command.CommandText = """
                    ALTER TABLE storage ADD COLUMN active_revision TEXT;
                    UPDATE storage SET active_revision=(SELECT revision FROM reports ORDER BY position DESC LIMIT 1);
                    ALTER TABLE storage ADD COLUMN retention_generation INTEGER NOT NULL DEFAULT 0;
                    CREATE INDEX batch_position ON batches(last_position);
                    CREATE TABLE expired (position INTEGER PRIMARY KEY);
                    INSERT INTO expired SELECT position FROM identities EXCEPT SELECT position FROM reports;
                    PRAGMA user_version=2;
                    """;
                command.ExecuteNonQuery();
                goto case 2;
            case 2:
                // Indexes ordered by signal stream put every appended row on a different leaf page,
                // which the writer cannot sustain. A signal is read through the report stream that
                // carries it; streams says which, and whether it declares source times of its own.
                command.CommandText = """
                    CREATE TABLE streams (provider TEXT NOT NULL, entity TEXT, signal TEXT NOT NULL,
                        report TEXT NOT NULL, own_source INTEGER NOT NULL);
                    CREATE INDEX stream_report ON streams(provider,signal,entity,report,own_source);
                    INSERT INTO streams SELECT DISTINCT s.provider,s.entity,s.signal,r.report,s.source IS NOT r.source
                        FROM signals s JOIN reports r USING(position);
                    DROP INDEX signal_source;
                    DROP INDEX signal_received;
                    PRAGMA user_version=3;
                    """;
                command.ExecuteNonQuery();
                break;
            case 3:
                break;
            default:
                throw new NotSupportedException("Unsupported history schema.");
        }
        _ = Boundary(tx);
        tx.Commit();
        if (Environment.GetEnvironmentVariable("PROF_DROP") is { } drop)
        {
            using var d = db.CreateCommand();
            d.CommandText = drop;
            d.ExecuteNonQuery();
        }
    }

    private const string InitialSchema = """
        CREATE TABLE storage (
            singleton INTEGER PRIMARY KEY CHECK(singleton=1), lineage TEXT NOT NULL,
            high INTEGER NOT NULL, expired_through INTEGER NOT NULL, retention_cutoff INTEGER);
        INSERT INTO storage VALUES(1,$lineage,0,-1,NULL);

        -- Each manifest includes its immutable schema documents.
        CREATE TABLE catalogs (revision TEXT PRIMARY KEY NOT NULL, manifest TEXT NOT NULL);
        CREATE TABLE batches (digest BLOB PRIMARY KEY NOT NULL, last_position INTEGER NOT NULL);
        CREATE TABLE identities (ref TEXT PRIMARY KEY NOT NULL, position INTEGER UNIQUE NOT NULL);
        CREATE TABLE reports (
            position INTEGER PRIMARY KEY REFERENCES identities(position),
            provider TEXT NOT NULL, entity TEXT, report TEXT NOT NULL,
            revision TEXT NOT NULL REFERENCES catalogs(revision), schema_version INTEGER NOT NULL,
            source_session TEXT, observation TEXT, gateway TEXT NOT NULL, sequence INTEGER NOT NULL,
            source INTEGER, received INTEGER NOT NULL, payload TEXT NOT NULL,
            validity INTEGER NOT NULL, flags INTEGER NOT NULL, generation INTEGER);
        CREATE TABLE signals (
            position INTEGER NOT NULL REFERENCES reports(position) ON DELETE CASCADE,
            ordinal INTEGER NOT NULL, provider TEXT NOT NULL, entity TEXT, signal TEXT NOT NULL,
            source INTEGER, received INTEGER NOT NULL, effective INTEGER NOT NULL,
            value TEXT, availability INTEGER NOT NULL, flags INTEGER NOT NULL,
            PRIMARY KEY(position,ordinal), UNIQUE(position,signal)) WITHOUT ROWID;
        CREATE INDEX report_source ON reports(provider,entity,report,source,position);
        CREATE INDEX report_received ON reports(provider,entity,report,received,position);
        CREATE INDEX signal_source ON signals(provider,entity,signal,source,position) WHERE source IS NOT NULL;
        CREATE INDEX signal_received ON signals(provider,entity,signal,received,position);
        CREATE INDEX retention ON reports(received,position);

        CREATE TABLE recorder_markers (id INTEGER PRIMARY KEY, gateway TEXT NOT NULL,
            event INTEGER NOT NULL, received INTEGER NOT NULL);
        CREATE TABLE coverage (start INTEGER NOT NULL, end INTEGER NOT NULL);
        CREATE TABLE gaps (start INTEGER NOT NULL, end INTEGER NOT NULL, reason TEXT NOT NULL,
            uncertain INTEGER NOT NULL, lost_count INTEGER, provider TEXT);
        PRAGMA user_version=1;
        """;
}
