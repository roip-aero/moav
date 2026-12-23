using System.Globalization;
using Microsoft.Data.Sqlite;
using Moav.Application.History.Models;

namespace Moav.Infrastructure.Sqlite;

public sealed partial class SqliteHistoryStore : IDisposable
{
    private readonly string path;
    private readonly SemaphoreSlim writer = new(1, 1);

    public void Dispose() => writer.Dispose();

    public SqliteHistoryStore(string fileName)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(fileName);
        path = Path.GetFullPath(fileName);
        using var db = OpenConnection(SqliteOpenMode.ReadWriteCreate);
        Migrate(db);
    }

    internal SqliteConnection OpenReader() => OpenConnection(SqliteOpenMode.ReadOnly);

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

    internal async Task<T> WriteAsync<T>(Func<SqliteTransaction, T> action, CancellationToken token)
    {
        await writer.WaitAsync(token).ConfigureAwait(false);
        try
        {
            using var db = OpenConnection(SqliteOpenMode.ReadWrite);
            using var transaction = db.BeginTransaction();
            token.ThrowIfCancellationRequested();
            var result = action(transaction);
            token.ThrowIfCancellationRequested();
            transaction.Commit();
            return result;
        }
        finally
        {
            writer.Release();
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
