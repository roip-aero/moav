using System.Diagnostics;
using Moav.Contracts.Errors;

namespace Moav.Gateway.Api;

/// <summary>
/// RFC 9457 problem responses with the stable <c>code</c> and <c>traceId</c> extensions. Never contains exception details.
/// </summary>
internal static class ApiProblems
{
    /// <summary>Trace identifier of the current request: the W3C activity ID when tracing, else the request identifier.</summary>
    public static string TraceId(HttpContext context) => Activity.Current?.Id ?? context.TraceIdentifier;

    public static IResult Create(HttpContext context, int status, string code, string title, string? detail = null, object? errors = null,
        string? correlationId = null)
    {
        ArgumentNullException.ThrowIfNull(context);
        var extensions = new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            [ProblemExtensions.Code] = code,
            [ProblemExtensions.TraceId] = TraceId(context),
        };
        if (errors is not null)
        {
            extensions[ProblemExtensions.Errors] = errors;
        }

        if (correlationId is not null)
        {
            extensions[ProblemExtensions.CorrelationId] = correlationId;
        }

        return TypedResults.Problem(detail, statusCode: status, title: title, extensions: extensions);
    }

    public static IResult Validation(HttpContext context, string detail, string code = ErrorCodes.ValidationFailed, object? errors = null) =>
        Create(context, StatusCodes.Status400BadRequest, code, "The request is invalid.", detail, errors);

    public static IResult NotFound(HttpContext context, string detail) =>
        Create(context, StatusCodes.Status404NotFound, ErrorCodes.NotFound, "The resource was not found.", detail);

    public static IResult ProviderUnavailable(HttpContext context) =>
        Create(
            context,
            StatusCodes.Status503ServiceUnavailable,
            ErrorCodes.ProviderUnavailable,
            "The data service is unavailable.",
            "No provider catalog is available. Check /health/ready.");

    /// <summary>
    /// Fills in <c>code</c> and <c>traceId</c> for problem responses produced by the framework (status code pages, the
    /// exception handler) so every problem response carries both extensions.
    /// </summary>
    public static void Customize(ProblemDetailsContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        var extensions = context.ProblemDetails.Extensions;
        var status = context.ProblemDetails.Status ?? context.HttpContext.Response.StatusCode;
        extensions.TryAdd(ProblemExtensions.Code, DefaultCode(status));
        if (status == StatusCodes.Status405MethodNotAllowed)
        {
            context.ProblemDetails.Detail ??= "The requested HTTP method is not supported for this resource.";
        }

        if (!extensions.ContainsKey(ProblemExtensions.TraceId))
        {
            extensions[ProblemExtensions.TraceId] = TraceId(context.HttpContext);
        }
    }

    private static string DefaultCode(int status) => status switch
    {
        StatusCodes.Status400BadRequest or StatusCodes.Status415UnsupportedMediaType => ErrorCodes.ValidationFailed,
        StatusCodes.Status404NotFound => ErrorCodes.NotFound,
        StatusCodes.Status405MethodNotAllowed => "METHOD_NOT_ALLOWED",
        >= StatusCodes.Status500InternalServerError => ErrorCodes.InternalError,
        _ => "HTTP_ERROR",
    };
}
