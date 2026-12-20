using Moav.Gateway.Health;
using Moav.ServiceDefaults;

var builder = WebApplication.CreateBuilder(args);

builder.AddServiceDefaults();

// Safe HTTP defaults: RFC 9457 problem details for errors and status codes, never stack traces.
builder.Services.AddProblemDetails();
builder.WebHost.ConfigureKestrel(kestrel => kestrel.AddServerHeader = false);

// No provider is composed before M1, so data services are reported as unavailable.
builder.Services.AddHealthChecks()
    .AddCheck<NoProviderHealthCheck>(NoProviderHealthCheck.Name, tags: [HealthEndpoints.ReadyTag]);

var app = builder.Build();

// WebApplication adds the developer exception page only in Development; elsewhere the
// exception handler writes a problem details response without exception details.
app.UseExceptionHandler();
app.UseStatusCodePages();

app.MapDefaultEndpoints();

app.Run();

/// <summary>Entry point; public so integration tests can host the gateway.</summary>
public partial class Program;
