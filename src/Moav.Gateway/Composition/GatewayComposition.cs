using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Options;
using Moav.Application;
using Moav.Contracts.Serialization;
using Moav.Gateway.Api;
using Moav.Gateway.Diagnostics;
using Moav.Gateway.Health;
using Moav.Gateway.Hubs;
using Moav.Gateway.Runtime;
using Moav.ServiceDefaults;

namespace Moav.Gateway.Composition;

/// <summary>Registers the gateway core: options, runtime, REST and hub serialization, error handling and readiness.</summary>
internal static class GatewayComposition
{
    public static IServiceCollection AddGatewayCore(this IServiceCollection services)
    {
        // Typed options; invalid supplied values fail startup with the option path in the message.
        services.AddOptions<ProviderOptions>().BindConfiguration(ProviderOptions.SectionName).ValidateOnStart();
        services.AddSingleton<IValidateOptions<ProviderOptions>, ProviderOptionsValidator>();
        services.AddOptions<IngestionOptions>().BindConfiguration(IngestionOptions.SectionName).ValidateOnStart();
        services.AddSingleton<IValidateOptions<IngestionOptions>, IngestionOptionsValidator>();

        services.TryAddSingleton(TimeProvider.System);
        services.AddSingleton<GatewayRuntime>();
        services.AddSingleton<GatewayMetrics>();
        services.AddSingleton<SubscriptionDispatcher>();
        services.AddHostedService<ProviderHostedService>();

        // One wire contract for REST and the hub (camelCase, enum strings, int64 strings, UTC timestamps).
        services.ConfigureHttpJsonOptions(options => MoavJson.Configure(options.SerializerOptions));
        services.AddSignalR().AddJsonProtocol(options => MoavJson.Configure(options.PayloadSerializerOptions));

        // RFC 9457 problem details everywhere, never stack traces; binding failures are 400 VALIDATION_FAILED.
        services.AddProblemDetails(options => options.CustomizeProblemDetails = ApiProblems.Customize);
        services.Configure<RouteHandlerOptions>(options => options.ThrowOnBadRequest = true);
        services.AddExceptionHandler<BadRequestExceptionHandler>();

        // Readiness: "no provider configured" until a provider is composed, then the provider runtime state.
        services.AddHealthChecks().Add(new HealthCheckRegistration(
            NoProviderHealthCheck.Name,
            static provider => provider.GetRequiredService<GatewayRuntime>().IsConfigured
                ? ActivatorUtilities.CreateInstance<ProviderReadinessCheck>(provider)
                : new NoProviderHealthCheck(),
            failureStatus: null,
            tags: [HealthEndpoints.ReadyTag]));

        return services;
    }
}
