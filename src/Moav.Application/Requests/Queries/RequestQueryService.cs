using Moav.Application.Requests.Abstractions;
using Moav.Contracts.Observations;
using Moav.Contracts.Requests;

namespace Moav.Application.Requests.Queries;

/// <summary>Authoritative reads of durable requests as public resources. Needs neither a provider nor a hub connection.</summary>
public sealed class RequestQueryService(IRequestQueries queries)
{
    /// <summary>Page size when a caller states none.</summary>
    public const int DefaultLimit = 100;

    /// <summary>Largest page a caller may ask for.</summary>
    public const int MaximumLimit = 500;

    /// <summary>Returns the detail, or null when the request is unknown or purged.</summary>
    public async Task<RequestDetail?> GetAsync(string requestId, CancellationToken cancellationToken) =>
        (await queries.GetAsync(requestId, cancellationToken).ConfigureAwait(false))?.Detail;

    /// <summary>Returns one page of summaries, newest acceptance first.</summary>
    /// <exception cref="ArgumentException">The cursor or limit is invalid.</exception>
    public async Task<Page<RequestSummary>> ListAsync(RequestQuery query, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(query);
        ThrowIfLimitInvalid(query.Limit);
        var page = await queries.QueryAsync(query, cancellationToken).ConfigureAwait(false);
        return new([.. page.Items.Select(Summary)], page.NextCursor, page.NextCursor is not null, null);
    }

    /// <summary>Returns one page of events in revision order, or null when the request is unknown.</summary>
    /// <exception cref="ArgumentException">The cursor or limit is invalid.</exception>
    public async Task<Page<RequestEvent>?> EventsAsync(string requestId, int limit, string? cursor, CancellationToken cancellationToken)
    {
        ThrowIfLimitInvalid(limit);
        var page = await queries.ReadEventsAsync(requestId, limit, cursor, cancellationToken).ConfigureAwait(false);
        return page is null ? null : new(page.Items, page.NextCursor, page.NextCursor is not null, null);
    }

    private static void ThrowIfLimitInvalid(int limit)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(limit, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(limit, MaximumLimit);
    }

    private static RequestSummary Summary(StoredRequest request)
    {
        var detail = request.Detail;
        return new(detail.RequestId, detail.ProviderId, detail.OperationId, detail.OperationVersion, detail.Status, detail.Revision,
            detail.AcceptedAt, detail.UpdatedAt, detail.Outcome?.Result is not null, detail.EntityId, detail.CorrelationId,
            detail.ApplicationId, detail.ClientId);
    }
}
