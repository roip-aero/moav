using Moav.Contracts.Subscriptions;
using Moav.Gateway.Api;
using Moav.Gateway.Composition;
using Moav.Gateway.Hubs;
using Moav.ServiceDefaults;

var builder = WebApplication.CreateBuilder(args);

builder.AddServiceDefaults();
builder.WebHost.ConfigureKestrel(kestrel => kestrel.AddServerHeader = false);

// Options, the provider runtime (composed from Provider:Type), REST and hub serialization, problem details and readiness.
builder.Services.AddGatewayCore();

var app = builder.Build();

// WebApplication adds the developer exception page only in Development; elsewhere the
// exception handler writes a problem details response without exception details.
app.UseExceptionHandler();
app.UseStatusCodePages();

app.MapDefaultEndpoints();
app.MapGatewayApi();
app.MapHub<CommunicationHub>(HubNames.Route);

app.Run();

/// <summary>Entry point; public so integration tests can host the gateway.</summary>
public partial class Program;
