using System.Globalization;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using Moav.Application.Requests.Abstractions;
using Moav.Contracts.Catalog;
using Moav.Contracts.Requests;
using Moav.Infrastructure.Sqlite.Requests;

namespace Moav.Application.Tests.Requests.Sqlite;

/// <summary>A temporary requests.db with invented synthetic requests.</summary>
public abstract class LedgerFixture : IDisposable
{
    protected static readonly DateTimeOffset Start = new(2026, 3, 1, 12, 0, 0, TimeSpan.Zero);

    private readonly string directory = Directory.CreateTempSubdirectory("moav-requests-").FullName;

    protected LedgerFixture() => Ledger = Open();

    protected string DatabasePath => Path.Combine(directory, "requests.db");

    protected SqliteRequestLedger Ledger { get; }

    protected static CancellationToken Token => TestContext.Current.CancellationToken;

    protected SqliteRequestLedger Open() => new(DatabasePath);

    protected static JsonElement Json(string text)
    {
        using var document = JsonDocument.Parse(text);
        return document.RootElement.Clone();
    }

    protected static NewRequest Request(
        string id,
        string? key = null,
        string fingerprint = "fingerprint-1",
        DateTimeOffset? acceptedAt = null,
        string operationId = "synthetic.echo",
        string providerId = "synthetic.source",
        string? applicationId = "app-1",
        string? clientId = "client-1",
        string? correlationId = "correlation-1",
        string input = """{"count":5}""",
        bool supportsProgress = true)
    {
        var at = acceptedAt ?? Start;
        return new(
            id,
            new SubmitRequest(providerId, operationId, 2, key ?? "key-" + id, Json(input), "unit-x", correlationId,
                applicationId, clientId, 30_000),
            fingerprint,
            new RequestExecutionContext("adapter-1", "catalog-r1", "source-r1", "operation-fingerprint",
                new OperationSchemaReference("synthetic.input", 3), new OperationSchemaReference("synthetic.output", 4),
                Cancellable: true, supportsProgress, "group-1", 2),
            at,
            at.AddSeconds(30));
    }

    protected async Task<StoredRequest> AdmitAsync(NewRequest request)
    {
        var result = await Ledger.AdmitAsync(request, 1000, Token);
        Assert.Equal(AdmissionDisposition.Accepted, result.Disposition);
        return result.Request!;
    }

    protected async Task<StoredRequest> MoveAsync(StoredRequest current, RequestStatus status, DateTimeOffset at,
        JsonElement? result = null, RequestError? error = null)
    {
        var moved = await Ledger.TransitionAsync(
            new RequestTransition(current.Detail.RequestId, current.Detail.Revision, status, at, result, error), Token);
        Assert.Equal(TransitionDisposition.Committed, moved.Disposition);
        return moved.Request!;
    }

    protected long Scalar(string sql)
    {
        using var db = Raw();
        using var command = db.CreateCommand();
        command.CommandText = sql;
        return Convert.ToInt64(command.ExecuteScalar(), CultureInfo.InvariantCulture);
    }

    protected void Execute(string sql)
    {
        using var db = Raw();
        using var command = db.CreateCommand();
        command.CommandText = sql;
        command.ExecuteNonQuery();
    }

    protected SqliteConnection Raw()
    {
        var db = new SqliteConnection($"Data Source={DatabasePath};Pooling=False");
        db.Open();
        return db;
    }

    public void Dispose()
    {
        Directory.Delete(directory, recursive: true);
        GC.SuppressFinalize(this);
    }
}
