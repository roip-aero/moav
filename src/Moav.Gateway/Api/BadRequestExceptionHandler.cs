using Microsoft.AspNetCore.Diagnostics;
using Microsoft.AspNetCore.Mvc;
using Moav.Contracts.Errors;

namespace Moav.Gateway.Api;

/// <summary>
/// Maps request binding failures (malformed JSON, missing body, unparsable parameters, wrong content type) to a 4xx problem
/// response with code <c>VALIDATION_FAILED</c> instead of a 500. Other exceptions fall through to the default handler.
/// </summary>
internal sealed class BadRequestExceptionHandler(IProblemDetailsService problemDetails) : IExceptionHandler
{
    public async ValueTask<bool> TryHandleAsync(HttpContext httpContext, Exception exception, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(httpContext);
        if (exception is not BadHttpRequestException badRequest)
        {
            return false;
        }

        httpContext.Response.StatusCode = badRequest.StatusCode;
        var problem = new ProblemDetails
        {
            Status = badRequest.StatusCode,
            Title = "The request is invalid.",
            Detail = badRequest.Message,
        };
        problem.Extensions[ProblemExtensions.Code] = ErrorCodes.ValidationFailed;
        problem.Extensions[ProblemExtensions.TraceId] = ApiProblems.TraceId(httpContext);

        return await problemDetails.TryWriteAsync(new ProblemDetailsContext
        {
            HttpContext = httpContext,
            ProblemDetails = problem,
            Exception = exception,
        }).ConfigureAwait(false);
    }
}
