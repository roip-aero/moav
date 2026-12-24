using System.Text.Json.Nodes;
using Microsoft.Net.Http.Headers;
using Microsoft.OpenApi;
using Moav.Application.Requests.Abstractions;
using Moav.Application.Requests.Admission;
using Moav.Application.Requests.Execution;
using Moav.Application.Requests.Queries;
using Moav.Contracts.Errors;
using Moav.Contracts.Observations;
using Moav.Contracts.Requests;
using Moav.Contracts.Serialization;

namespace Moav.Gateway.Api;

/// <summary>
/// Durable submission, cancellation and authoritative reads of requests. The request services are resolved per call: a host
/// that supplies none answers <c>503 LEDGER_UNAVAILABLE</c>.
/// </summary>
internal static class RequestEndpoints
{
    private const string Json = "application/json";

    /// <summary>
    /// Registers the API's request services over the ports the host supplies: <see cref="IRequestAdmissionStore"/>,
    /// <see cref="IRequestQueries"/>, <see cref="IRequestNotifications"/>, <see cref="IAdmissionEnvironment"/> and
    /// <see cref="IRequestDispatch"/>.
    /// </summary>
    public static IServiceCollection AddRequestApi(this IServiceCollection services, RequestExecutionOptions options)
    {
        services.AddSingleton(provider => new RequestAdmissionService(
            provider.GetRequiredService<IRequestAdmissionStore>(),
            provider.GetRequiredService<IAdmissionEnvironment>(),
            provider.GetRequiredService<IRequestDispatch>(),
            provider.GetRequiredService<IRequestNotifications>(),
            provider.GetRequiredService<TimeProvider>(),
            options));
        services.AddSingleton(provider => new RequestQueryService(provider.GetRequiredService<IRequestQueries>()));
        return services;
    }

    public static void Map(RouteGroupBuilder api)
    {
        api.MapPost("/requests", SubmitAsync)
            .Accepts<SubmitRequest>(Json)
            .Produces<RequestAccepted>(StatusCodes.Status202Accepted)
            .ProducesProblem(400).ProducesProblem(404).ProducesProblem(409).ProducesProblem(415).ProducesProblem(422)
            .ProducesProblem(429).ProducesProblem(503)
            .AddOpenApiOperationTransformer((operation, _, _) =>
            {
                ((OpenApiRequestBody)operation.RequestBody!).Required = true;
                ((OpenApiResponse)operation.Responses!["202"]).Headers = new Dictionary<string, IOpenApiHeader>
                {
                    [HeaderNames.Location] = new OpenApiHeader { Schema = new OpenApiSchema { Type = JsonSchemaType.String } },
                };
                return Task.CompletedTask;
            });
        api.MapPost("/requests/{requestId}/cancel", CancelAsync)
            .Produces<RequestDetail>().ProducesProblem(404).ProducesProblem(409).ProducesProblem(503);
        api.MapGet("/requests", ListAsync)
            .Produces<Page<RequestSummary>>().ProducesProblem(400).ProducesProblem(503)
            .AddOpenApiOperationTransformer((operation, _, _) =>
            {
                foreach (var parameter in operation.Parameters!.OfType<OpenApiParameter>())
                {
                    if (parameter.Name == "status")
                    {
                        parameter.Schema = new OpenApiSchema
                        {
                            Type = JsonSchemaType.String,
                            Enum = [.. Enum.GetNames<RequestStatus>().Select(name => JsonValue.Create(StatusName(name)))],
                        };
                    }
                    else if (parameter.Name is "from" or "to")
                    {
                        parameter.Schema = new OpenApiSchema { Type = JsonSchemaType.String, Format = "date-time" };
                    }
                }

                return Task.CompletedTask;
            });
        api.MapGet("/requests/{requestId}", GetAsync)
            .Produces<RequestDetail>().ProducesProblem(404).ProducesProblem(503);
        api.MapGet("/requests/{requestId}/events", EventsAsync)
            .Produces<Page<RequestEvent>>().ProducesProblem(400).ProducesProblem(404).ProducesProblem(503);
    }

    private static async Task<IResult> SubmitAsync(HttpContext context, CancellationToken cancellationToken)
    {
        if (context.RequestServices.GetService<RequestAdmissionService>() is not { } admission)
        {
            return LedgerUnavailable(context);
        }

        var body = await ReadBodyAsync(context.Request.Body, cancellationToken).ConfigureAwait(false);
        var outcome = await admission.SubmitAsync(body, cancellationToken).ConfigureAwait(false);
        if (outcome.Rejection is { } rejection)
        {
            return Problem(context, rejection);
        }

        var detail = outcome.Request!.Detail;
        return TypedResults.Accepted(
            $"{GatewayApi.Prefix}/requests/{detail.RequestId}",
            new RequestAccepted(detail.RequestId, detail.Status, detail.Revision, outcome.Replayed));
    }

    private static async Task<IResult> CancelAsync(HttpContext context, string requestId, CancellationToken cancellationToken)
    {
        if (context.RequestServices.GetService<IRequestDispatch>() is not { } dispatch)
        {
            return LedgerUnavailable(context);
        }

        try
        {
            var outcome = await dispatch.CancelAsync(requestId, cancellationToken).ConfigureAwait(false);
            return outcome.Disposition switch
            {
                CancellationDisposition.NotFound => UnknownRequest(context),
                CancellationDisposition.NotCancellable => ApiProblems.Create(context, StatusCodes.Status409Conflict,
                    ErrorCodes.RequestNotCancellable, "The request cannot be cancelled.",
                    "The running operation does not support cancellation.", correlationId: outcome.Request!.Detail.CorrelationId),
                _ => TypedResults.Ok(outcome.Request!.Detail),
            };
        }
        catch (RequestLedgerUnavailableException)
        {
            return LedgerUnavailable(context);
        }
    }

    private static Task<IResult> GetAsync(HttpContext context, string requestId, CancellationToken cancellationToken) =>
        QueryAsync(context, async queries =>
            await queries.GetAsync(requestId, cancellationToken).ConfigureAwait(false) is { } detail
                ? TypedResults.Ok(detail)
                : UnknownRequest(context));

    private static Task<IResult> EventsAsync(
        HttpContext context, string requestId, int? limit, string? cursor, CancellationToken cancellationToken)
    {
        var take = limit ?? RequestQueryService.DefaultLimit;
        if (take is < 1 or > RequestQueryService.MaximumLimit)
        {
            return Task.FromResult(InvalidLimit(context));
        }

        return QueryAsync(context, async queries =>
            await queries.EventsAsync(requestId, take, cursor, cancellationToken).ConfigureAwait(false) is { } page
                ? TypedResults.Ok(page)
                : UnknownRequest(context));
    }

    private static Task<IResult> ListAsync(
        HttpContext context,
        string? applicationId,
        string? clientId,
        string? correlationId,
        string? from,
        string? to,
        string? providerId,
        string? operationId,
        string? status,
        int? limit,
        string? cursor,
        CancellationToken cancellationToken)
    {
        var take = limit ?? RequestQueryService.DefaultLimit;
        if (take is < 1 or > RequestQueryService.MaximumLimit)
        {
            return Task.FromResult(InvalidLimit(context));
        }

        foreach (var (name, value) in new[]
        {
            (nameof(applicationId), applicationId), (nameof(clientId), clientId), (nameof(correlationId), correlationId),
            (nameof(providerId), providerId), (nameof(operationId), operationId),
        })
        {
            if (value is { Length: 0 or > Contracts.Identity.ResourceId.MaxLength })
            {
                return Task.FromResult(ApiProblems.Validation(context, $"{name} must have 1 to 256 characters."));
            }
        }

        RequestStatus? state = null;
        if (status is not null)
        {
            var match = Enum.GetValues<RequestStatus>().Where(s => StatusName(s.ToString()) == status).ToList();
            if (match.Count == 0)
            {
                return Task.FromResult(ApiProblems.Validation(context, "status is not a request status."));
            }

            state = match[0];
        }

        if (!TryTime(from, out var after) || !TryTime(to, out var before))
        {
            return Task.FromResult(ApiProblems.Validation(context, "from and to must be UTC timestamps."));
        }

        if (after > before)
        {
            return Task.FromResult(ApiProblems.Validation(context, "from must not be later than to."));
        }

        var query = new RequestQuery(
            applicationId, clientId, correlationId, after, before, providerId, operationId, state, take, cursor);
        return QueryAsync(context, async queries =>
            TypedResults.Ok(await queries.ListAsync(query, cancellationToken).ConfigureAwait(false)));
    }

    private static async Task<IResult> QueryAsync(HttpContext context, Func<RequestQueryService, Task<IResult>> query)
    {
        if (context.RequestServices.GetService<RequestQueryService>() is not { } queries)
        {
            return LedgerUnavailable(context);
        }

        try
        {
            return await query(queries).ConfigureAwait(false);
        }
        catch (RequestLedgerUnavailableException)
        {
            return LedgerUnavailable(context);
        }
        catch (ArgumentException error) when (error.ParamName == "cursor")
        {
            return ApiProblems.Validation(context, "cursor is invalid.");
        }
    }

    /// <summary>Reads one byte past the largest body at most, so admission can tell that it is too large.</summary>
    private static async Task<ReadOnlyMemory<byte>> ReadBodyAsync(Stream body, CancellationToken cancellationToken)
    {
        using var buffer = new MemoryStream();
        var chunk = new byte[16 * 1024];
        int read;
        while (buffer.Length <= SubmissionEnvelope.MaximumBodyBytes &&
            (read = await body.ReadAsync(chunk, cancellationToken).ConfigureAwait(false)) > 0)
        {
            buffer.Write(chunk, 0, read);
        }

        return buffer.ToArray();
    }

    private static IResult Problem(HttpContext context, AdmissionRejection rejection)
    {
        var (status, title) = rejection.Failure switch
        {
            AdmissionFailure.Malformed => (StatusCodes.Status400BadRequest, "The request is invalid."),
            AdmissionFailure.UnknownOperation => (StatusCodes.Status404NotFound, "The operation was not found."),
            AdmissionFailure.Conflict => (StatusCodes.Status409Conflict, "The submission conflicts."),
            AdmissionFailure.Unprocessable => (StatusCodes.Status422UnprocessableEntity, "The submission cannot be processed."),
            AdmissionFailure.Capacity => (StatusCodes.Status429TooManyRequests, "Capacity is exhausted."),
            _ => (StatusCodes.Status503ServiceUnavailable, "The service is unavailable."),
        };
        var errors = rejection.Field is null
            ? null
            : new Dictionary<string, string[]>(StringComparer.Ordinal) { [rejection.Field] = [rejection.Detail] };
        return ApiProblems.Create(context, status, rejection.Code, title, rejection.Detail, errors, rejection.CorrelationId);
    }

    private static IResult LedgerUnavailable(HttpContext context) =>
        ApiProblems.Create(context, StatusCodes.Status503ServiceUnavailable, ErrorCodes.LedgerUnavailable,
            "The service is unavailable.", "The request ledger is unavailable.");

    private static IResult UnknownRequest(HttpContext context) => ApiProblems.NotFound(context, "The request is not known.");

    private static IResult InvalidLimit(HttpContext context) =>
        ApiProblems.Validation(context, $"limit must be between 1 and {RequestQueryService.MaximumLimit}.");

    private static string StatusName(string name) => System.Text.Json.JsonNamingPolicy.CamelCase.ConvertName(name);

    private static bool TryTime(string? text, out DateTimeOffset? value)
    {
        value = null;
        if (text is null)
        {
            return true;
        }

        if (!(text.EndsWith('Z') || text.EndsWith("+00:00", StringComparison.Ordinal)) || !UtcTimestamp.TryParse(text, out var parsed))
        {
            return false;
        }

        value = parsed;
        return true;
    }
}
