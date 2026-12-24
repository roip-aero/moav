using Microsoft.Data.Sqlite;
using Moav.Application.Requests.Abstractions;

namespace Moav.Infrastructure.Sqlite.Requests;

/// <summary>
/// The durable request ledger in its own database file, independent of observation history. Every write is one
/// transaction with full synchronization. Connections live only for one call, so there is nothing to dispose.
/// </summary>
public sealed partial class SqliteRequestLedger : IRequestLedger
{
    private readonly string path;
    private readonly int busyTimeoutSeconds;

    // SQLite allows one writer. Queueing here avoids busy retries between callers of this instance.
    private readonly Lock writer = new();

    /// <summary>Creates or verifies the ledger in <paramref name="fileName"/>.</summary>
    /// <exception cref="NotSupportedException">The file is not a request ledger of a supported version.</exception>
    /// <exception cref="RequestLedgerUnavailableException">The file cannot be opened.</exception>
    public SqliteRequestLedger(string fileName)
        : this(fileName, 3)
    {
    }

    internal SqliteRequestLedger(string fileName, int busyTimeoutSeconds)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(fileName);
        path = Path.GetFullPath(fileName);
        this.busyTimeoutSeconds = busyTimeoutSeconds;
        try
        {
            using var db = Open(SqliteOpenMode.ReadWriteCreate);
            RequestSchema.Initialize(db);
        }
        catch (SqliteException error)
        {
            throw Unavailable(error);
        }
    }

    /// <summary>Test seam: runs after a write's statements and before its commit.</summary>
    internal Action? BeforeCommit { get; set; }

    private static RequestLedgerUnavailableException Unavailable(Exception error) =>
        new("The request ledger is unavailable.", error);

    private SqliteConnection Open(SqliteOpenMode mode)
    {
        var db = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = path,
            Mode = mode,
            ForeignKeys = true,
            DefaultTimeout = busyTimeoutSeconds,
            Pooling = false,
        }.ToString());
        try
        {
            db.Open();
            using var configure = db.CreateCommand();
            configure.CommandText = "PRAGMA synchronous=FULL;";
            configure.ExecuteNonQuery();
            return db;
        }
        catch
        {
            db.Dispose();
            throw;
        }
    }

    // Microsoft.Data.Sqlite is synchronous, so the port's tasks complete before they are returned.
    private Task<T> Write<T>(Func<SqliteTransaction, T> action, CancellationToken cancellationToken)
    {
        if (cancellationToken.IsCancellationRequested)
        {
            return Task.FromCanceled<T>(cancellationToken);
        }

        try
        {
            lock (writer)
            {
                // ReadWrite never creates: a lost database must not reappear empty and forget its keys.
                using var db = Open(SqliteOpenMode.ReadWrite);
                using var transaction = db.BeginTransaction();
                var result = action(transaction);
                BeforeCommit?.Invoke();
                cancellationToken.ThrowIfCancellationRequested();
                transaction.Commit();
                return Task.FromResult(result);
            }
        }
        catch (SqliteException error)
        {
            return Task.FromException<T>(Unavailable(error));
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return Task.FromCanceled<T>(cancellationToken);
        }
    }

    /// <summary>Runs reads in one snapshot.</summary>
    private Task<T> Read<T>(Func<SqliteTransaction, T> action, CancellationToken cancellationToken)
    {
        if (cancellationToken.IsCancellationRequested)
        {
            return Task.FromCanceled<T>(cancellationToken);
        }

        try
        {
            using var db = Open(SqliteOpenMode.ReadOnly);
            using var transaction = db.BeginTransaction(deferred: true);
            return Task.FromResult(action(transaction));
        }
        catch (SqliteException error)
        {
            return Task.FromException<T>(Unavailable(error));
        }
    }

    private static SqliteCommand Command(SqliteTransaction transaction, string sql,
        params (string Name, object? Value)[] parameters)
    {
        var command = transaction.Connection!.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = sql;
        foreach (var (name, value) in parameters)
        {
            command.Parameters.AddWithValue(name, value ?? DBNull.Value);
        }

        return command;
    }

    private static int Execute(SqliteTransaction transaction, string sql,
        params (string Name, object? Value)[] parameters)
    {
        using var command = Command(transaction, sql, parameters);
        return command.ExecuteNonQuery();
    }
}
