using System.Globalization;
using System.Text.Json;
using Moav.Client.Internal;
using Moav.Contracts.Catalog;
using Moav.Contracts.Observations;
using Moav.Contracts.Requests;

namespace Moav.Client;

public sealed record RequestFilter(string? ApplicationId = null, string? ClientId = null, string? CorrelationId = null,
    DateTimeOffset? From = null, DateTimeOffset? To = null, string? ProviderId = null, string? OperationId = null, RequestStatus? Status = null);

public partial interface ICommunicationClient
{
    Task<Page<OperationDescriptor>> GetOperationsAsync(string? providerId = null, int? limit = null, string? cursor = null, string? search = null, CancellationToken cancellationToken = default);

    Task<OperationDescriptor> GetOperationAsync(string operationId, string? providerId = null, CancellationToken cancellationToken = default);

    Task<Page<RequestSummary>> GetRequestsAsync(RequestFilter? filter = null, int? limit = null, string? cursor = null, CancellationToken cancellationToken = default);

    Task<Page<RequestEvent>> GetRequestEventsAsync(string requestId, int? limit = null, string? cursor = null, CancellationToken cancellationToken = default);

    Task<RequestDetail> CancelRequestAsync(string requestId, CancellationToken cancellationToken = default);

    /// <summary>Submit durable work with a caller-owned idempotency key.</summary>
    Task<RequestHandle> SubmitAsync(SubmitRequest request, CancellationToken cancellationToken = default);

    /// <summary>Submit and wait for terminal detail. Cancellation only stops the local call.</summary>
    Task<RequestDetail> ExecuteAsync(SubmitRequest request, CancellationToken cancellationToken = default);

    /// <summary>Read authoritative request state, including any terminal outcome.</summary>
    Task<RequestDetail> GetRequestAsync(string requestId, CancellationToken cancellationToken = default);
}

public sealed partial class CommunicationClient
{
    public Task<Page<OperationDescriptor>> GetOperationsAsync(string? providerId = null, int? limit = null, string? cursor = null, string? search = null, CancellationToken cancellationToken = default) =>
        RestAsync(token => rest.GetAsync<Page<OperationDescriptor>>(RestTransport.Query("operations",
            ("providerId", providerId), ("search", search), ("limit", Limit(limit)), ("cursor", cursor)), token), cancellationToken);

    public Task<OperationDescriptor> GetOperationAsync(string operationId, string? providerId = null, CancellationToken cancellationToken = default) =>
        RestAsync(token => rest.GetAsync<OperationDescriptor>(RestTransport.Query("operations/" + Uri.EscapeDataString(operationId),
            ("providerId", providerId)), token), cancellationToken);

    public Task<Page<RequestSummary>> GetRequestsAsync(RequestFilter? filter = null, int? limit = null, string? cursor = null, CancellationToken cancellationToken = default) =>
        RestAsync(token => rest.GetAsync<Page<RequestSummary>>(RestTransport.Query("requests",
            ("applicationId", filter?.ApplicationId), ("clientId", filter?.ClientId), ("correlationId", filter?.CorrelationId),
            ("from", Timestamp(filter?.From)), ("to", Timestamp(filter?.To)), ("providerId", filter?.ProviderId),
            ("operationId", filter?.OperationId), ("status", filter?.Status is { } status ? JsonNamingPolicy.CamelCase.ConvertName(status.ToString()) : null),
            ("limit", Limit(limit)), ("cursor", cursor)), token), cancellationToken);

    public Task<Page<RequestEvent>> GetRequestEventsAsync(string requestId, int? limit = null, string? cursor = null, CancellationToken cancellationToken = default) =>
        RestAsync(token => rest.GetAsync<Page<RequestEvent>>(RestTransport.Query(RequestPath(requestId) + "/events",
            ("limit", Limit(limit)), ("cursor", cursor)), token), cancellationToken);

    public Task<RequestDetail> CancelRequestAsync(string requestId, CancellationToken cancellationToken = default) =>
        RestAsync(async token => ValidateDetail(requestId, (await rest.SendAsync<RequestDetail>(HttpMethod.Post, RequestPath(requestId) + "/cancel",
            null, null, token, maxAttempts: 1).ConfigureAwait(false)).Value!), cancellationToken);

    private static string? Limit(int? limit) => limit?.ToString(CultureInfo.InvariantCulture);

    private static string? Timestamp(DateTimeOffset? value) => value?.UtcDateTime.ToString("O", CultureInfo.InvariantCulture);

    public async Task<RequestHandle> SubmitAsync(SubmitRequest request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentException.ThrowIfNullOrWhiteSpace(request.IdempotencyKey);
        var body = request with { ApplicationId = request.ApplicationId ?? options.ApplicationId };
        var ack = await RestAsync(token => rest.PostIdempotentAsync<SubmitRequest, RequestAccepted>("requests", body, token), cancellationToken).ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(ack.RequestId) || ack.Revision < 1 || !Enum.IsDefined(ack.Status))
        {
            throw new MoavConnectionException("Invalid request acknowledgement.");
        }
        return new RequestHandle(this, ack, time, lifetime.Token);
    }

    public async Task<RequestDetail> ExecuteAsync(SubmitRequest request, CancellationToken cancellationToken = default)
    {
        await using var handle = await SubmitAsync(request, cancellationToken).ConfigureAwait(false);
        return await handle.WaitAsync(cancellationToken).ConfigureAwait(false);
    }

    public Task<RequestDetail> GetRequestAsync(string requestId, CancellationToken cancellationToken = default) =>
        RestAsync(async token => ValidateDetail(requestId, await rest.GetAsync<RequestDetail>(RequestPath(requestId), token).ConfigureAwait(false)), cancellationToken);

    internal static bool IsTerminal(RequestStatus status) => status is RequestStatus.Succeeded or RequestStatus.Failed
        or RequestStatus.Cancelled or RequestStatus.TimedOut or RequestStatus.Indeterminate;

    private static RequestDetail ValidateDetail(string requestId, RequestDetail detail)
    {
        if (detail.RequestId != requestId || !Enum.IsDefined(detail.Status) || detail.Revision < 1
            || IsTerminal(detail.Status) != (detail.Outcome != null)
            || (detail.Status == RequestStatus.Failed && detail.Outcome?.Error is null)
            || (detail.Outcome?.Error is { } error && (detail.Status == RequestStatus.Succeeded
                || string.IsNullOrWhiteSpace(error.Code) || string.IsNullOrWhiteSpace(error.Message)))
            || (detail.Status == RequestStatus.Succeeded) != (detail.Outcome?.Result is not null))
        {
            throw new MoavConnectionException("Invalid request detail.");
        }
        return detail;
    }

    private static string RequestPath(string id)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(id);
        return "requests/" + Uri.EscapeDataString(id);
    }
}
