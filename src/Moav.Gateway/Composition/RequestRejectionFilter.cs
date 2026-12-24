using Moav.Gateway.Api;
using Moav.Gateway.Diagnostics;

namespace Moav.Gateway.Composition;

/// <summary>Counts submissions that were answered with an error. Only the status code is recorded, never the body.</summary>
internal sealed class RequestRejectionFilter(RequestMetrics metrics) : IStartupFilter
{
    private const string Submissions = GatewayApi.Prefix + "/requests";

    public Action<IApplicationBuilder> Configure(Action<IApplicationBuilder> next) => app =>
    {
        app.Use(async (context, following) =>
        {
            await following(context).ConfigureAwait(false);
            var status = context.Response.StatusCode;
            if (status >= StatusCodes.Status400BadRequest && HttpMethods.IsPost(context.Request.Method) &&
                context.Request.Path.Equals(Submissions, StringComparison.OrdinalIgnoreCase) &&
                context.GetEndpoint() is not null)
            {
                metrics.Rejected(status);
            }
        });
        next(app);
    };
}
