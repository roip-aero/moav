using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.Configuration;

namespace Moav.Gateway.Tests;

/// <summary>Hosts the gateway in memory with no OTLP exporter and no network listener.</summary>
public sealed class GatewayFactory : WebApplicationFactory<Program>
{
    private readonly HostFiles files = new();

    protected override void Dispose(bool disposing)
    {
        base.Dispose(disposing);
        if (disposing)
        {
            files.Dispose();
        }
    }

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        ArgumentNullException.ThrowIfNull(builder);

        // Explicitly clear any exporter endpoint inherited from the environment.
        builder.UseSetting("OTEL_EXPORTER_OTLP_ENDPOINT", string.Empty);
        builder.UseEnvironment("Production");
        builder.ConfigureAppConfiguration((_, configuration) => configuration.AddInMemoryCollection(files.Settings()));
    }
}
