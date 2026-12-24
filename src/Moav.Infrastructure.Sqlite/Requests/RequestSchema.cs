using System.Globalization;
using Microsoft.Data.Sqlite;

namespace Moav.Infrastructure.Sqlite.Requests;

/// <summary>Versioned schema of requests.db. Times are UTC ticks; statuses are <c>RequestStatus</c> numbers.</summary>
internal static class RequestSchema
{
    private const long ApplicationId = 0x4D524551; // "MREQ"
    private const long Version = 1;

    // AUTOINCREMENT keeps acceptance sequences strictly increasing after a purge.
    private const string Create = """
        CREATE TABLE requests (
            sequence INTEGER PRIMARY KEY AUTOINCREMENT,
            request_id TEXT NOT NULL UNIQUE,
            idempotency_key TEXT NOT NULL UNIQUE,
            fingerprint TEXT NOT NULL,
            provider_id TEXT NOT NULL, operation_id TEXT NOT NULL, operation_version INTEGER NOT NULL,
            entity_id TEXT, correlation_id TEXT, application_id TEXT, client_id TEXT,
            input TEXT NOT NULL,
            adapter_instance_id TEXT NOT NULL, catalog_revision TEXT NOT NULL, source_revision TEXT NOT NULL,
            operation_fingerprint TEXT NOT NULL,
            input_schema_id TEXT NOT NULL, input_schema_version INTEGER NOT NULL,
            output_schema_id TEXT NOT NULL, output_schema_version INTEGER NOT NULL,
            cancellable INTEGER NOT NULL, supports_progress INTEGER NOT NULL,
            concurrency_key TEXT NOT NULL, concurrency_limit INTEGER NOT NULL,
            status INTEGER NOT NULL, revision INTEGER NOT NULL,
            accepted_at INTEGER NOT NULL, deadline INTEGER NOT NULL, updated_at INTEGER NOT NULL,
            progress TEXT, cancellation_requested_at INTEGER,
            completed_at INTEGER, effect_uncertain INTEGER NOT NULL,
            result TEXT, error_code TEXT, error_message TEXT);
        CREATE TABLE events (
            sequence INTEGER NOT NULL REFERENCES requests(sequence) ON DELETE CASCADE,
            revision INTEGER NOT NULL, status INTEGER NOT NULL, occurred_at INTEGER NOT NULL,
            has_result INTEGER NOT NULL, progress TEXT, error_code TEXT, error_message TEXT,
            PRIMARY KEY(sequence,revision)) WITHOUT ROWID;
        CREATE TABLE late_evidence (
            id INTEGER PRIMARY KEY,
            sequence INTEGER NOT NULL REFERENCES requests(sequence) ON DELETE CASCADE,
            observed_at INTEGER NOT NULL, code TEXT NOT NULL, detail TEXT NOT NULL);
        CREATE INDEX request_accepted ON requests(accepted_at,sequence);
        CREATE INDEX request_application ON requests(application_id,accepted_at,sequence);
        CREATE INDEX request_client ON requests(client_id,accepted_at,sequence);
        CREATE INDEX request_correlation ON requests(correlation_id,accepted_at,sequence);
        CREATE INDEX request_provider ON requests(provider_id,accepted_at,sequence);
        CREATE INDEX request_operation ON requests(operation_id,accepted_at,sequence);
        CREATE INDEX request_status ON requests(status,accepted_at,sequence);
        CREATE INDEX request_unresolved ON requests(sequence) WHERE completed_at IS NULL;
        CREATE INDEX request_completed ON requests(completed_at,sequence) WHERE completed_at IS NOT NULL;
        CREATE INDEX evidence_request ON late_evidence(sequence,id);
        """;

    /// <summary>Creates or verifies the schema. A file that is not a current request ledger is left unchanged.</summary>
    public static void Initialize(SqliteConnection db)
    {
        using var command = db.CreateCommand();
        // Reject a foreign file before changing its journal mode. One snapshot, so a concurrent initialization is seen
        // either completely or not at all.
        using (var snapshot = db.BeginTransaction(deferred: true))
        {
            command.Transaction = snapshot;
            _ = IsEmpty(command);
        }

        command.Transaction = null;
        command.CommandText = "PRAGMA journal_mode=WAL";
        if (command.ExecuteScalar() is not "wal")
        {
            throw new NotSupportedException("The request ledger requires write-ahead logging.");
        }

        using var transaction = db.BeginTransaction();
        command.Transaction = transaction;
        // Checked again under the write lock: another instance may have initialized the file.
        if (IsEmpty(command))
        {
            command.CommandText = FormattableString.Invariant(
                $"{Create}PRAGMA application_id={ApplicationId}; PRAGMA user_version={Version};");
            command.ExecuteNonQuery();
        }

        transaction.Commit();
    }

    private static bool IsEmpty(SqliteCommand command)
    {
        var application = Read(command, "PRAGMA application_id");
        var version = Read(command, "PRAGMA user_version");
        if (application == ApplicationId && version == Version)
        {
            return false;
        }

        if (application == 0 && version == 0 && Read(command, "SELECT COUNT(*) FROM sqlite_master") == 0)
        {
            return true;
        }

        throw new NotSupportedException("Unsupported request ledger schema.");
    }

    private static long Read(SqliteCommand command, string sql)
    {
        command.CommandText = sql;
        return Convert.ToInt64(command.ExecuteScalar(), CultureInfo.InvariantCulture);
    }
}
