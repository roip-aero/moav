using System.Buffers.Text;
using System.Collections.Immutable;
using System.Globalization;
using System.Text;
using Microsoft.Data.Sqlite;
using Moav.Application.Requests.Abstractions;
using Moav.Application.Requests.Queries;
using Moav.Contracts.Requests;

namespace Moav.Infrastructure.Sqlite.Requests;

public sealed partial class SqliteRequestLedger
{
    /// <summary>Largest page of any query.</summary>
    public const int MaximumPageSize = 1000;

    /// <inheritdoc />
    public Task<StoredRequest?> FindByKeyAsync(string idempotencyKey, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(idempotencyKey);
        return Read(transaction => FindKey(transaction, idempotencyKey), cancellationToken);
    }

    /// <inheritdoc />
    public Task<StoredRequest?> GetAsync(string requestId, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(requestId);
        return Read(transaction => FindById(transaction, requestId), cancellationToken);
    }

    /// <inheritdoc />
    /// <exception cref="ArgumentException">The cursor or limit is invalid.</exception>
    public Task<RequestLedgerPage<StoredRequest>> QueryAsync(RequestQuery query, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(query);
        ThrowIfPageSizeInvalid(query.Limit);

        // Only supplied filters appear in the statement, so each can use its index. The text is constant; values are
        // always parameters.
        var conditions = new List<string>();
        var parameters = new List<(string, object?)> { ("$limit", query.Limit + 1) };
        void Filter(string condition, string name, object? value)
        {
            if (value is not null)
            {
                conditions.Add(condition);
                parameters.Add((name, value));
            }
        }

        Filter("application_id=$application", "$application", query.ApplicationId);
        Filter("client_id=$client", "$client", query.ClientId);
        Filter("correlation_id=$correlation", "$correlation", query.CorrelationId);
        Filter("provider_id=$provider", "$provider", query.ProviderId);
        Filter("operation_id=$operation", "$operation", query.OperationId);
        Filter("status=$status", "$status", (int?)query.Status);
        Filter("accepted_at>=$from", "$from", query.From?.UtcTicks);
        Filter("accepted_at<$to", "$to", query.To?.UtcTicks);
        if (query.Cursor is not null)
        {
            var position = Decode(query.Cursor, 2);
            conditions.Add("(accepted_at, sequence) < ($cursorAt, $cursorSequence)");
            parameters.Add(("$cursorAt", position[0]));
            parameters.Add(("$cursorSequence", position[1]));
        }

        var where = conditions.Count == 0 ? string.Empty : "WHERE " + string.Join(" AND ", conditions);
        var clauses = where + " ORDER BY accepted_at DESC, sequence DESC LIMIT $limit";
        if (RequestQueryService.SummaryDestination(query) is { } summaries)
        {
            return Read(transaction => ReadSummaries(transaction, clauses, [.. parameters], query.Limit, summaries),
                cancellationToken);
        }

        return Read(
            transaction => Page(
                ReadRequests(transaction, clauses, [.. parameters]),
                query.Limit,
                last => Encode(last.Detail.AcceptedAt.UtcTicks, last.Sequence)),
            cancellationToken);
    }

    /// <inheritdoc />
    /// <exception cref="ArgumentException">The cursor or limit is invalid.</exception>
    public Task<RequestLedgerPage<RequestEvent>?> ReadEventsAsync(string requestId, int limit, string? cursor,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(requestId);
        ThrowIfPageSizeInvalid(limit);
        var after = cursor is null ? 0 : Decode(cursor, 1)[0];
        return Read(transaction => Events(transaction, requestId, limit, after), cancellationToken);
    }

    /// <inheritdoc />
    public Task<ImmutableArray<StoredRequest>> ReadUnresolvedAsync(long afterSequence, int limit,
        CancellationToken cancellationToken)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(limit);
        return Read(
            transaction => ReadRequests(transaction,
                "WHERE completed_at IS NULL AND sequence > $after ORDER BY sequence LIMIT $limit",
                ("$after", afterSequence), ("$limit", limit)).ToImmutableArray(),
            cancellationToken);
    }

    /// <summary>Late evidence of a request in recording order; empty when the request is unknown.</summary>
    public Task<ImmutableArray<LateEvidence>> ReadLateEvidenceAsync(string requestId,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(requestId);
        return Read(
            transaction =>
            {
                using var command = Command(transaction,
                    """
                    SELECT e.observed_at, e.code, e.detail FROM late_evidence e
                    JOIN requests r ON r.sequence=e.sequence WHERE r.request_id=$id ORDER BY e.id
                    """,
                    ("$id", requestId));
                using var row = command.ExecuteReader();
                var evidence = ImmutableArray.CreateBuilder<LateEvidence>();
                while (row.Read())
                {
                    evidence.Add(new(requestId, Time(row.GetInt64(0)), row.GetString(1), row.GetString(2)));
                }

                return evidence.ToImmutable();
            },
            cancellationToken);
    }

    private static RequestLedgerPage<StoredRequest> ReadSummaries(SqliteTransaction transaction, string clauses,
        (string Name, object? Value)[] parameters, int limit, ICollection<RequestSummary> summaries)
    {
        const string Select = """
            SELECT sequence, request_id, provider_id, operation_id, operation_version, status, revision,
                   accepted_at, updated_at, result IS NOT NULL AS has_result, entity_id, correlation_id,
                   application_id, client_id FROM requests
            """;
        using var command = Command(transaction, Select + " " + clauses, parameters);
        using var row = command.ExecuteReader();
        while (row.Read())
        {
            var accepted = Number(row, "accepted_at");
            summaries.Add(new(Required(row, "request_id"), Required(row, "provider_id"), Required(row, "operation_id"),
                Small(row, "operation_version"), (RequestStatus)Small(row, "status"), Number(row, "revision"),
                Time(accepted), Time(Number(row, "updated_at")), Number(row, "has_result") != 0,
                Text(row, "entity_id"), Text(row, "correlation_id"), Text(row, "application_id"), Text(row, "client_id")));
            if (summaries.Count == limit)
            {
                var sequence = Number(row, "sequence");
                return new([], row.Read() ? Encode(accepted, sequence) : null);
            }
        }

        return new([], null);
    }

    private static RequestLedgerPage<RequestEvent>? Events(SqliteTransaction transaction, string requestId, int limit,
        long after)
    {
        using var find = Command(transaction, "SELECT sequence FROM requests WHERE request_id=$id", ("$id", requestId));
        if (find.ExecuteScalar() is not long sequence)
        {
            return null;
        }

        using var command = Command(transaction,
            """
            SELECT revision, status, occurred_at, has_result, progress, error_code, error_message FROM events
            WHERE sequence=$sequence AND revision>$after ORDER BY revision LIMIT $limit
            """,
            ("$sequence", sequence), ("$after", after), ("$limit", limit + 1));
        using var row = command.ExecuteReader();
        var events = new List<RequestEvent>();
        while (row.Read())
        {
            events.Add(new(requestId, Number(row, "revision"), (RequestStatus)Small(row, "status"),
                Time(Number(row, "occurred_at")), Number(row, "has_result") != 0, Progress(row), Error(row)));
        }

        return Page(events, limit, last => Encode(last.Revision));
    }

    /// <summary>Trims the look-ahead row read to learn whether another page exists.</summary>
    private static RequestLedgerPage<T> Page<T>(List<T> rows, int limit, Func<T, string> cursorOf) =>
        rows.Count > limit
            ? new([.. rows.Take(limit)], cursorOf(rows[limit - 1]))
            : new([.. rows], null);

    private static void ThrowIfPageSizeInvalid(int limit)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(limit);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(limit, MaximumPageSize);
    }

    private static string Encode(params long[] position) =>
        Base64Url.EncodeToString(Encoding.ASCII.GetBytes(string.Join(':', position)));

    private static long[] Decode(string cursor, int parts)
    {
        if (cursor.Length <= 64 && Base64Url.IsValid(cursor))
        {
            var fields = Encoding.ASCII.GetString(Base64Url.DecodeFromChars(cursor)).Split(':');
            var position = new long[parts];
            if (fields.Length == parts && Enumerable.Range(0, parts).All(i =>
                long.TryParse(fields[i], NumberStyles.None, CultureInfo.InvariantCulture, out position[i])))
            {
                return position;
            }
        }

        throw new ArgumentException("The cursor is invalid.", nameof(cursor));
    }
}
