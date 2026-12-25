using Microsoft.AspNetCore.SignalR;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Options;
using Moav.Application;
using Moav.Application.Catalog;
using Moav.Application.History.Contracts;
using Moav.Application.History.Maintenance;
using Moav.Application.History.Models;
using Moav.Application.History.Recording;
using Moav.Application.Ingestion;
using Moav.Application.Requests.Abstractions;
using Moav.Application.Requests.Admission;
using Moav.Application.Requests.Notifications;
using Moav.Application.Requests.Queries;
using Moav.Contracts.Serialization;
using Moav.Gateway.Api;
using Moav.Gateway.Diagnostics;
using Moav.Gateway.Health;
using Moav.Gateway.Hubs;
using Moav.Gateway.Runtime;
using Moav.Infrastructure.Sqlite;
using Moav.Provider.Abstractions;
using Moav.ServiceDefaults;

namespace Moav.Gateway.Composition;

/// <summary>Registers the gateway core: options, runtime, REST and hub serialization, error handling and readiness.</summary>
internal static class GatewayComposition
{
    /// <summary>
    /// Typed options with their validators (invalid or present-but-empty supplied values fail startup with the option path
    /// in the message),
    /// the clock and the provider factory. Shared by the host and <c>--validate-config</c>.
    /// </summary>
    public static IServiceCollection AddGatewayConfiguration(this IServiceCollection services)
    {
        services.AddOptions<ProviderOptions>().BindConfiguration(ProviderOptions.SectionName).ValidateOnStart();
        services.AddSingleton<IValidateOptions<ProviderOptions>, ProviderOptionsValidator>();
        services.AddOptions<IngestionOptions>().BindConfiguration(IngestionOptions.SectionName).ValidateOnStart();
        services.AddSingleton<IValidateOptions<IngestionOptions>, IngestionOptionsValidator>();
        services.AddSingleton<IValidateOptions<ProviderOptions>>(sp =>
            new SuppliedValueValidator<ProviderOptions>(sp.GetRequiredService<IConfiguration>(), ProviderOptions.SectionName));
        services.AddSingleton<IValidateOptions<IngestionOptions>>(sp =>
            new SuppliedValueValidator<IngestionOptions>(sp.GetRequiredService<IConfiguration>(), IngestionOptions.SectionName));
        services.AddOptions<HistoryOptions>().BindConfiguration("History").ValidateOnStart();
        services.AddSingleton<IValidateOptions<HistoryOptions>, HistoryOptionsValidator>();
        services.AddSingleton<IValidateOptions<HistoryOptions>>(sp =>
            new SuppliedValueValidator<HistoryOptions>(sp.GetRequiredService<IConfiguration>(), "History"));
        services.AddOptions<RequestOptions>().BindConfiguration(RequestOptions.SectionName).ValidateOnStart();
        services.AddSingleton<IValidateOptions<RequestOptions>, RequestOptionsValidator>();
        services.AddSingleton<IValidateOptions<RequestOptions>>(sp =>
            new SuppliedValueValidator<RequestOptions>(sp.GetRequiredService<IConfiguration>(), RequestOptions.SectionName));
        services.AddOptions<GatewayOptions>().BindConfiguration(GatewayOptions.SectionName).ValidateOnStart();
        services.AddSingleton<IValidateOptions<GatewayOptions>, GatewayOptionsValidator>();
        services.AddSingleton<IValidateOptions<GatewayOptions>>(sp =>
            new SuppliedValueValidator<GatewayOptions>(sp.GetRequiredService<IConfiguration>(), GatewayOptions.SectionName));
        services.AddOptions<DeliveryOptions>().BindConfiguration(IngestionOptions.SectionName)
            .Validate(options => options.MaxConnections > 0, "Ingestion:MaxConnections must be positive.")
            .ValidateOnStart();
        services.AddSingleton<IValidateOptions<DeliveryOptions>>(sp =>
            new SuppliedValueValidator<DeliveryOptions>(sp.GetRequiredService<IConfiguration>(), IngestionOptions.SectionName));
        services.TryAddSingleton(TimeProvider.System);
        services.TryAddSingleton<IProviderFactory, ProviderComposition>();
        return services;
    }

    // The application maintenance loop supplies a one-hour cutoff. Shift only normal cleanup.
    private sealed class RetentionPolicy(IHistoryMaintenance inner, HistoryOptions options, TimeProvider time, GatewayMetrics metrics)
        : IHistoryMaintenance
    {
        public async Task<RetentionResult> ApplyRetentionAsync(RetentionRequest request, CancellationToken cancellationToken)
        {
            var started = time.GetTimestamp();
            try
            {
                return await inner.ApplyRetentionAsync(request.UnderPressure ? request : request with
                {
                    ReceivedBefore = request.ReceivedBefore.AddMinutes(60 - options.RetentionMinutes)
                }, cancellationToken).ConfigureAwait(false);
            }
            finally
            {
                metrics.RetentionApplied(time.GetElapsedTime(started));
            }
        }
    }

    public static IServiceCollection AddGatewayCore(this IServiceCollection services)
    {
        services.AddGatewayConfiguration();
        services.AddSingleton<LoggerFactory>();
        services.Replace(ServiceDescriptor.Singleton<ILoggerFactory, GatewayLoggerFactory>());
        services.AddSingleton<GatewayRuntime>();
        services.AddSingleton<OperationalHealth>();
        services.TryAddSingleton<IHistoryStore>(sp =>
            new SqliteHistoryStore(sp.GetRequiredService<IOptions<HistoryOptions>>().Value.Path));
        // Resolve only after catalog compilation. The runtime owns the recorder's bounded async drain.
        services.AddSingleton<Func<HistoryRecorder>>(sp => () =>
        {
            var options = sp.GetRequiredService<IOptions<HistoryOptions>>().Value;
            var store = sp.GetRequiredService<IHistoryStore>();
            var time = sp.GetRequiredService<TimeProvider>();
            return new HistoryRecorder(store, time, new(options.Capacity, options.BatchSize)
            {
                MaxAttempts = options.MaxAttempts,
                RetryDelay = TimeSpan.FromMilliseconds(options.RetryDelayMs),
                MaxRetryDelay = TimeSpan.FromMilliseconds(options.MaxRetryDelayMs),
                FlushInterval = TimeSpan.FromMilliseconds(options.FlushIntervalMs),
                ShutdownTimeout = TimeSpan.FromMilliseconds(options.ShutdownTimeoutMs),
                BatchWritten = sp.GetRequiredService<GatewayMetrics>().HistoryBatchWritten
            });
        });
        services.AddSingleton(sp =>
        {
            var options = sp.GetRequiredService<IOptions<HistoryOptions>>().Value;
            var store = sp.GetRequiredService<IHistoryStore>();
            var time = sp.GetRequiredService<TimeProvider>();
            return new HistoryMaintenance(new RetentionPolicy(store, options, time, sp.GetRequiredService<GatewayMetrics>()), time,
                usage => usage.DatabaseBytes + usage.WalBytes - usage.ReusableBytes > options.BudgetBytes,
                options.MaintenanceBatchSize);
        });
        services.AddSingleton<HistoryRuntime>();
        services.AddSingleton<GatewayMetrics>();
        services.AddSingleton<FailureLimiter>();
        // Every gateway meter is exported (operations.md "Evidence and degradation"). The request meter is added with requests.
        services.AddOpenTelemetry().WithMetrics(metrics => metrics
            .AddMeter(IngestionMetrics.MeterName)
            .AddMeter(GatewayMetrics.MeterName));
        services.AddSingleton<SubscriptionDispatcher>();
        // Startup filters wrap in registration order: a refused origin must not reach the connection ceiling.
        services.AddSingleton<IStartupFilter, OriginFilter>();
        services.AddSingleton<IStartupFilter, ConnectionCeiling>();
        // The hosted service compiles through this, which applies the configured catalog ceilings.
        services.TryAddSingleton<Func<ProviderCatalog, string, int, CompiledCatalog>>(sp =>
        {
            var limits = sp.GetRequiredService<IOptions<GatewayOptions>>().Value.ToCatalogLimits();
            return (catalog, adapter, depth) => CatalogCompiler.Compile(catalog, adapter, depth, limits: limits);
        });
        AddRequests(services);
        services.AddHostedService<ProviderHostedService>();

        // One wire contract for REST and the hub (camelCase, enum strings, int64 strings, UTC timestamps).
        services.ConfigureHttpJsonOptions(options => MoavJson.Configure(options.SerializerOptions));
        services.AddSignalR().AddJsonProtocol(options => MoavJson.Configure(options.PayloadSerializerOptions));

        // A maximal valid SubscribeSignals request (every allowed stream with maximum-length identifiers) must fit in one
        // hub message, so an oversized selection is answered with LIMIT_EXCEEDED instead of a closed connection.
        // Set on the global hub options, which the per-hub options copy (the gateway has a single hub).
        services.AddOptions<HubOptions>()
            .Configure<IOptions<IngestionOptions>, IOptions<RequestOptions>>((hub, ingestion, requests) =>
                hub.MaximumReceiveMessageSize = Math.Max(
                    MaxHubMessageBytes(ingestion.Value), MaxRequestFilterBytes(requests.Value)));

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

    // The ledger is opened only on first use, so a gateway without a provider never creates it.
    private static void AddRequests(IServiceCollection services)
    {
        services.AddSingleton<RequestNotificationBroker>();
        services.AddSingleton<RequestMetrics>();
        services.AddSingleton<RequestPublisher>();
        services.AddSingleton<GatewayLedger>();
        services.AddSingleton<RequestRuntime>();
        services.AddSingleton<IRequestNotifications>(sp => sp.GetRequiredService<RequestPublisher>());
        services.AddSingleton<IRequestAdmissionStore>(sp => sp.GetRequiredService<GatewayLedger>());
        services.AddSingleton<IRequestQueries>(sp => sp.GetRequiredService<GatewayLedger>());
        services.AddSingleton<IAdmissionEnvironment>(sp => sp.GetRequiredService<RequestRuntime>());
        services.AddSingleton<IRequestDispatch>(sp => sp.GetRequiredService<RequestRuntime>());
        services.AddSingleton(sp => new RequestAdmissionService(
            sp.GetRequiredService<IRequestAdmissionStore>(),
            sp.GetRequiredService<IAdmissionEnvironment>(),
            sp.GetRequiredService<IRequestDispatch>(),
            sp.GetRequiredService<IRequestNotifications>(),
            sp.GetRequiredService<TimeProvider>(),
            sp.GetRequiredService<IOptions<RequestOptions>>().Value.Execution()));
        services.AddSingleton(sp => new RequestQueryService(sp.GetRequiredService<IRequestQueries>()));
        services.AddSingleton<IStartupFilter, RequestRejectionFilter>();
        services.AddOpenTelemetry().WithMetrics(metrics => metrics.AddMeter(RequestMetrics.MeterName));
    }

    // A 256-character identifier can take six bytes per character once escaped.
    private static long MaxRequestFilterBytes(RequestOptions requests) =>
        Math.Min((16 * 1024) + (requests.MaxFilterIdsPerConnection * 1600L), 4 * 1024 * 1024);

    /// <summary>Envelope allowance plus one stream key of three 256-character identifiers per allowed stream, capped at 4 MiB.</summary>
    internal static long MaxHubMessageBytes(IngestionOptions ingestion)
    {
        const long Envelope = 16 * 1024;
        const long PerStream = 1024;
        const long Floor = 32 * 1024;
        const long Cap = 4 * 1024 * 1024;
        return Math.Clamp(Envelope + (Math.Max(ingestion.MaxSignalStreamsPerSubscription, ingestion.MaxReportStreamsPerSubscription) * PerStream), Floor, Cap);
    }
}
