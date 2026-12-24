using System.Text.Json;
using Microsoft.Data.Sqlite;
using Moav.Application.Requests.Abstractions;
using Moav.Contracts.Catalog;
using Moav.Contracts.Requests;
using Moav.Contracts.Serialization;
using Moav.Domain.Requests;

namespace Moav.Infrastructure.Sqlite.Requests;

public sealed partial class SqliteRequestLedger
{
    private const string RequestColumns = """
        sequence, request_id, fingerprint, provider_id, operation_id, operation_version, entity_id, correlation_id,
        application_id, client_id, input, adapter_instance_id, catalog_revision, source_revision,
        operation_fingerprint, input_schema_id, input_schema_version, output_schema_id, output_schema_version,
        cancellable, supports_progress, concurrency_key, concurrency_limit, status, revision, accepted_at, deadline,
        updated_at, progress, cancellation_requested_at, completed_at, effect_uncertain, result, error_code,
        error_message
        """;

    // Stored documents were validated on the way in; the reader must not impose a tighter depth.
    private static readonly JsonDocumentOptions StoredJson = new() { MaxDepth = 256 };

    private static long Ticks(DateTimeOffset value) => value.UtcTicks;

    private static DateTimeOffset Time(long ticks) => new(ticks, TimeSpan.Zero);

    private static JsonElement Parse(string text)
    {
        using var document = JsonDocument.Parse(text, StoredJson);
        return document.RootElement.Clone();
    }

    private static string? Text(SqliteDataReader row, string column)
    {
        var ordinal = row.GetOrdinal(column);
        return row.IsDBNull(ordinal) ? null : row.GetString(ordinal);
    }

    private static string Required(SqliteDataReader row, string column) => row.GetString(row.GetOrdinal(column));

    private static long Number(SqliteDataReader row, string column) => row.GetInt64(row.GetOrdinal(column));

    private static int Small(SqliteDataReader row, string column) => checked((int)Number(row, column));

    private static DateTimeOffset? OptionalTime(SqliteDataReader row, string column)
    {
        var ordinal = row.GetOrdinal(column);
        return row.IsDBNull(ordinal) ? null : Time(row.GetInt64(ordinal));
    }

    private static string? Serialize(RequestProgress? progress) =>
        progress is null ? null : JsonSerializer.Serialize(progress, MoavJson.Options);

    private static RequestProgress? Progress(SqliteDataReader row) => Text(row, "progress") is { } text
        ? JsonSerializer.Deserialize<RequestProgress>(text, MoavJson.Options)
        : null;

    private static RequestError? Error(SqliteDataReader row) => Text(row, "error_code") is { } code
        ? new RequestError(code, Required(row, "error_message"))
        : null;

    private static StoredRequest ReadRequest(SqliteDataReader row)
    {
        var status = (RequestStatus)Small(row, "status");
        var outcome = RequestLifecycle.IsTerminal(status)
            ? new RequestOutcome(
                Time(Number(row, "completed_at")),
                Number(row, "effect_uncertain") != 0,
                Text(row, "result") is { } result ? Parse(result) : null,
                Error(row))
            : null;
        var detail = new RequestDetail(
            Required(row, "request_id"),
            Required(row, "provider_id"),
            Required(row, "operation_id"),
            Small(row, "operation_version"),
            status,
            Number(row, "revision"),
            Time(Number(row, "accepted_at")),
            Time(Number(row, "deadline")),
            Time(Number(row, "updated_at")),
            Parse(Required(row, "input")),
            Text(row, "entity_id"),
            Text(row, "correlation_id"),
            Text(row, "application_id"),
            Text(row, "client_id"),
            Progress(row),
            OptionalTime(row, "cancellation_requested_at"),
            outcome);
        var context = new RequestExecutionContext(
            Required(row, "adapter_instance_id"),
            Required(row, "catalog_revision"),
            Required(row, "source_revision"),
            Required(row, "operation_fingerprint"),
            new OperationSchemaReference(Required(row, "input_schema_id"), Small(row, "input_schema_version")),
            new OperationSchemaReference(Required(row, "output_schema_id"), Small(row, "output_schema_version")),
            Number(row, "cancellable") != 0,
            Number(row, "supports_progress") != 0,
            Required(row, "concurrency_key"),
            Small(row, "concurrency_limit"));
        return new(Number(row, "sequence"), detail, context, Required(row, "fingerprint"));
    }

    private static List<StoredRequest> ReadRequests(SqliteTransaction transaction, string clauses,
        params (string Name, object? Value)[] parameters)
    {
        using var command = Command(transaction, $"SELECT {RequestColumns} FROM requests {clauses}", parameters);
        using var row = command.ExecuteReader();
        var requests = new List<StoredRequest>();
        while (row.Read())
        {
            requests.Add(ReadRequest(row));
        }

        return requests;
    }

    private static StoredRequest? FindById(SqliteTransaction transaction, string requestId) =>
        ReadRequests(transaction, "WHERE request_id=$id", ("$id", requestId)).SingleOrDefault();

    private static StoredRequest? FindKey(SqliteTransaction transaction, string idempotencyKey) =>
        ReadRequests(transaction, "WHERE idempotency_key=$key", ("$key", idempotencyKey)).SingleOrDefault();
}
