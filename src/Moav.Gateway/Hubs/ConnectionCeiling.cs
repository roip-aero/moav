using Moav.Contracts.Errors;
using Moav.Contracts.Subscriptions;
using Moav.Gateway.Api;
using Moav.Gateway.Runtime;

namespace Moav.Gateway.Hubs;

/// <summary>
/// Refuses hub negotiation while the gateway is at its connection ceiling, so a client receives an HTTP 429 problem with
/// <see cref="ErrorCodes.ConnectionLimitExceeded"/> before any connection exists (operations.md "Resource ceilings").
/// </summary>
internal sealed class ConnectionCeiling : IStartupFilter
{
    public const string Detail =
        "The gateway serves its maximum number of hub connections. Close an unused connection or retry later with backoff.";

    public Action<IApplicationBuilder> Configure(Action<IApplicationBuilder> next) => app =>
    {
        app.Use(RefuseWhenFullAsync);
        next(app);
    };

    private static async Task RefuseWhenFullAsync(HttpContext context, RequestDelegate next)
    {
        // Without a provider there is no hub, and negotiation is an ordinary unknown route.
        if (HttpMethods.IsPost(context.Request.Method)
            && context.Request.Path.Equals(HubNames.Route + "/negotiate", StringComparison.OrdinalIgnoreCase)
            && context.RequestServices.GetRequiredService<GatewayRuntime>().IsConfigured
            && context.RequestServices.GetRequiredService<SubscriptionDispatcher>().ConnectionsExhausted)
        {
            await ApiProblems.Create(context, StatusCodes.Status429TooManyRequests, ErrorCodes.ConnectionLimitExceeded,
                "The connection limit is reached.", Detail).ExecuteAsync(context).ConfigureAwait(false);
            return;
        }

        await next(context).ConfigureAwait(false);
    }
}
