using OpenTelemetry;
using OpenTelemetry.Metrics;
using OpenTelemetry.Trace;

namespace Moav.Examples.Bff.Hosting;

/// <summary>
/// Standard instrumentation, exported only when <c>OTEL_EXPORTER_OTLP_ENDPOINT</c> is configured (Aspire sets it). The
/// BFF references public Moav packages only, so it wires this itself. Without it, trace context still propagates.
/// </summary>
internal static class Telemetry
{
    public static void AddTelemetry(this WebApplicationBuilder builder)
    {
        if (string.IsNullOrWhiteSpace(builder.Configuration["OTEL_EXPORTER_OTLP_ENDPOINT"]))
        {
            return;
        }

        builder.Logging.AddOpenTelemetry(logging =>
        {
            logging.IncludeFormattedMessage = true;
            logging.IncludeScopes = true;
        });
        builder.Services.AddOpenTelemetry()
            .WithMetrics(metrics => metrics.AddAspNetCoreInstrumentation().AddHttpClientInstrumentation())
            .WithTracing(tracing => tracing
                .AddAspNetCoreInstrumentation(options => options.Filter = context => !context.Request.Path.StartsWithSegments(Health.PathPrefix))
                .AddHttpClientInstrumentation())
            .UseOtlpExporter();
    }
}
