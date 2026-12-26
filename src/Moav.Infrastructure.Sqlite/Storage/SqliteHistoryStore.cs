using System.Globalization;
using Microsoft.Data.Sqlite;
using Moav.Application.History.Models;
using Moav.Application.History.Recording;

namespace Moav.Infrastructure.Sqlite;

public sealed partial class SqliteHistoryStore : IDisposable
{
    private readonly string path;
    private readonly SemaphoreSlim writer = new(1, 1);

    private readonly object lifetime = new();
    private int activeWriters;
    private bool disposed;
    // Only append batches share their page cache. Maintenance uses connection-local
    // temporary tables and retains its own short-lived connection.
    private SqliteConnection? appendConnection;
    private bool recording;
    // Paged reads would otherwise open the database and parse its schema once per page.
    private readonly Stack<SqliteConnection> idleReaders = new();
    private const int MaximumIdleReaders = 4;

    public void Dispose()
    {
        lock (lifetime)
        {
            CloseIdleReaders();
            if (!disposed && activeWriters == 0)
            {
                appendConnection?.Dispose();
                writer.Dispose();
            }
            disposed = true;
        }
    }

    public SqliteHistoryStore(string fileName)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(fileName);
        path = Path.GetFullPath(fileName);
        using var db = OpenConnection(SqliteOpenMode.ReadWriteCreate);
        Migrate(db);
    }

    internal SqliteConnection OpenReader() => OpenConnection(SqliteOpenMode.ReadOnly);

    private SqliteConnection RentReader()
    {
        lock (lifetime)
        {
            if (idleReaders.TryPop(out var idle))
            {
                return idle;
            }
        }
        return OpenReader();
    }

    private bool Recording
    {
        get
        {
            lock (lifetime)
            {
                return recording;
            }
        }
    }

    /// <summary>Like the appender, readers stay open only during a live recording session.</summary>
    private void ReturnReader(SqliteConnection db, bool reusable)
    {
        lock (lifetime)
        {
            if (reusable && recording && !disposed && idleReaders.Count < MaximumIdleReaders)
            {
                idleReaders.Push(db);
                return;
            }
        }
        db.Dispose();
    }

    // Call while holding lifetime.
    private void CloseIdleReaders()
    {
        while (idleReaders.TryPop(out var idle))
        {
            idle.Dispose();
        }
    }

    private SqliteConnection OpenConnection(SqliteOpenMode mode)
    {
        var db = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = path,
            Mode = mode,
            ForeignKeys = true,
            DefaultTimeout = 3,
            Pooling = false
        }.ToString());
        try
        {
            db.Open();
            using var configure = db.CreateCommand();
            configure.CommandText = "PRAGMA busy_timeout=250; PRAGMA synchronous=FULL;";
            configure.ExecuteNonQuery();
            return db;
        }
        catch
        {
            db.Dispose();
            throw;
        }
    }

    internal async Task<T> WriteAsync<T>(Func<SqliteTransaction, T> action, CancellationToken token,
        bool append = false, RecorderEvent? lifecycle = null)
    {
        lock (lifetime)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            activeWriters++;
        }
        var acquired = false;
        try
        {
            await writer.WaitAsync(token).ConfigureAwait(false);
            acquired = true;
            using var transient = append && recording ? null : OpenConnection(SqliteOpenMode.ReadWrite);
            var db = transient ?? (appendConnection ??= OpenAppender());
            using var transaction = db.BeginTransaction();
            token.ThrowIfCancellationRequested();
            var result = action(transaction);
            token.ThrowIfCancellationRequested();
            transaction.Commit();
            // Direct port calls must release the database between operations.
            // Only a live recording session owns a persistent handle.
            if (lifecycle == RecorderEvent.Started)
            {
                lock (lifetime)
                {
                    recording = true;
                }
            }
            else if (lifecycle == RecorderEvent.Stopped)
            {
                lock (lifetime)
                {
                    recording = false;
                    CloseIdleReaders();
                }
                appendConnection?.Dispose();
                appendConnection = null;
                lock (series.Gate)
                {
                    series.Clear();
                }
            }
            return result;
        }
        catch (SqliteException error) when (error.SqliteErrorCode is 5 or 6) // SQLITE_BUSY or SQLITE_LOCKED
        {
            throw new TransientStorageException("History writer is busy.", error);
        }
        finally
        {
            if (acquired)
            {
                writer.Release();
            }
            lock (lifetime)
            {
                if (--activeWriters == 0 && disposed)
                {
                    appendConnection?.Dispose();
                    writer.Dispose();
                }
            }
        }
    }

    private SqliteConnection OpenAppender()
    {
        var db = OpenConnection(SqliteOpenMode.ReadWrite);
        try
        {
            using var configure = db.CreateCommand();
            // Keep active stream leaves hot and checkpoint in larger groups. FULL
            // still syncs each commit. Existing databases retain their page size.
            configure.CommandText = "PRAGMA page_size";
            long pages = 64 * 1024 * 1024 / (long)configure.ExecuteScalar()!;
            configure.CommandText = FormattableString.Invariant($"PRAGMA cache_size=-65536; PRAGMA wal_autocheckpoint={pages};");
            configure.ExecuteNonQuery();
            return db;
        }
        catch
        {
            db.Dispose();
            throw;
        }
    }

    internal static SqliteCommand Prepare(SqliteTransaction tx, string sql, params string[] names)
    {
        var command = tx.Connection!.CreateCommand();
        command.Transaction = tx;
        command.CommandText = sql;
        foreach (var name in names)
        {
            command.Parameters.AddWithValue(name, DBNull.Value);
        }
        command.Prepare();
        return command;
    }

    internal static StoragePosition Boundary(SqliteTransaction tx)
    {
        using var command = Prepare(tx, "SELECT lineage, high FROM storage");
        using var row = command.ExecuteReader();
        if (!row.Read())
        {
            throw new InvalidDataException("Missing history lineage.");
        }
        return new(row.GetString(0), row.GetInt64(1).ToString(CultureInfo.InvariantCulture));
    }

    public Task<StoragePosition> GetPositionAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        using var db = OpenReader();
        using var tx = db.BeginTransaction(deferred: true);
        return Task.FromResult(Boundary(tx));
    }
}
