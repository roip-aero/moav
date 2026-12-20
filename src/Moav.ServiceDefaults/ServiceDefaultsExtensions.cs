using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Diagnostics.HealthChecks;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using OpenTelemetry;
using OpenTelemetry.Metrics;
using OpenTelemetry.Trace;

namespace Moav.ServiceDefaults;

/// <summary>
/// Shared hosting defaults: structured logging, OpenTelemetry (OTLP only when configured),
/// health probes, service discovery and HTTP resilience. Contains no business or domain models.
/// </summary>
public static class ServiceDefaultsExtensions
{
    /// <summary>Configuration key of the standard OTLP exporter endpoint.</summary>
    public const string OtlpEndpointKey = "OTEL_EXPORTER_OTLP_ENDPOINT";

    /// <summary>Default host shutdown deadline (operations.md, "Configuration and startup" step 5).</summary>
    public static readonly TimeSpan DefaultShutdownTimeout = TimeSpan.FromSeconds(15);

    // Host configuration key read by the generic host for HostOptions.ShutdownTimeout.
    private const string ShutdownTimeoutSecondsKey = "shutdownTimeoutSeconds";

    private const string SelfCheckName = "self";

    /// <summary>Adds the shared hosting defaults to an application builder.</summary>
    public static TBuilder AddServiceDefaults<TBuilder>(this TBuilder builder)
        where TBuilder : IHostApplicationBuilder
    {
        ArgumentNullException.ThrowIfNull(builder);

        builder.ConfigureShutdownTimeout();
        builder.ConfigureOpenTelemetry();
        builder.AddDefaultHealthChecks();

        builder.Services.AddServiceDiscovery();
        builder.Services.ConfigureHttpClientDefaults(http =>
        {
            http.AddStandardResilienceHandler();
            http.AddServiceDiscovery();
        });

        return builder;
    }

    /// <summary>
    /// Configures structured logs, traces and metrics. The OTLP exporter is added only when
    /// <c>OTEL_EXPORTER_OTLP_ENDPOINT</c> is configured, so the host runs without a collector.
    /// </summary>
    public static TBuilder ConfigureOpenTelemetry<TBuilder>(this TBuilder builder)
        where TBuilder : IHostApplicationBuilder
    {
        ArgumentNullException.ThrowIfNull(builder);

        if (string.Equals(builder.Configuration["DOTNET_RUNNING_IN_CONTAINER"], "true", StringComparison.OrdinalIgnoreCase))
        {
            // Container logging is JSON; native development keeps the developer console formatter.
            builder.Logging.AddJsonConsole();
        }

        builder.Logging.AddOpenTelemetry(logging =>
        {
            logging.IncludeFormattedMessage = true;
            logging.IncludeScopes = true;
        });

        builder.Services.AddOpenTelemetry()
            .WithMetrics(metrics => metrics
                .AddAspNetCoreInstrumentation()
                .AddHttpClientInstrumentation()
                .AddRuntimeInstrumentation())
            .WithTracing(tracing => tracing
                .AddSource(builder.Environment.ApplicationName)
                .AddAspNetCoreInstrumentation(options =>
                    options.Filter = context => !HealthEndpoints.IsProbePath(context.Request.Path.Value))
                .AddHttpClientInstrumentation());

        if (!string.IsNullOrWhiteSpace(builder.Configuration[OtlpEndpointKey]))
        {
            builder.Services.AddOpenTelemetry().UseOtlpExporter();
        }

        return builder;
    }

    /// <summary>Registers the liveness self-check that reports the essential process only.</summary>
    public static TBuilder AddDefaultHealthChecks<TBuilder>(this TBuilder builder)
        where TBuilder : IHostApplicationBuilder
    {
        ArgumentNullException.ThrowIfNull(builder);

        builder.Services.AddHealthChecks()
            .AddCheck(
                SelfCheckName,
                () => HealthCheckResult.Healthy("process is running"),
                tags: [HealthEndpoints.LiveTag]);

        return builder;
    }

    /// <summary>
    /// Maps <c>/health/live</c> (checks tagged <c>live</c>) and <c>/health/ready</c> (every check).
    /// Both return JSON without exception details and are never cached.
    /// </summary>
    public static WebApplication MapDefaultEndpoints(this WebApplication app)
    {
        ArgumentNullException.ThrowIfNull(app);

        app.MapHealthChecks(HealthEndpoints.LivePath, new HealthCheckOptions
        {
            Predicate = registration => registration.Tags.Contains(HealthEndpoints.LiveTag),
            ResponseWriter = HealthReportWriter.WriteAsync,
        });

        app.MapHealthChecks(HealthEndpoints.ReadyPath, new HealthCheckOptions
        {
            Predicate = static _ => true,
            ResponseWriter = HealthReportWriter.WriteAsync,
        });

        return app;
    }

    private static void ConfigureShutdownTimeout<TBuilder>(this TBuilder builder)
        where TBuilder : IHostApplicationBuilder
    {
        // An explicit host setting wins; otherwise apply the documented 15 second deadline.
        if (string.IsNullOrWhiteSpace(builder.Configuration[ShutdownTimeoutSecondsKey]))
        {
            builder.Services.Configure<HostOptions>(options => options.ShutdownTimeout = DefaultShutdownTimeout);
        }
    }
}
