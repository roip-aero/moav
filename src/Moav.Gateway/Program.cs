using Moav.Contracts.Subscriptions;
using Moav.Gateway.Api;
using Moav.Gateway.Composition;
using Moav.Gateway.Hubs;
using Moav.Gateway.Runtime;
using Moav.ServiceDefaults;

// --validate-config: validate options, compose the provider and prepare its catalog, then exit without serving.
if (ConfigValidation.IsRequested(args))
{
    return await ConfigValidation.RunAsync(args, Console.Out).ConfigureAwait(false);
}

var builder = WebApplication.CreateBuilder(args);

builder.AddServiceDefaults();
builder.WebHost.ConfigureKestrel(kestrel => kestrel.AddServerHeader = false);

// Options, the provider runtime (composed from Provider:Type), REST and hub serialization, problem details and readiness.
builder.Services.AddGatewayCore();
builder.Services.AddOpenApi(options => options
    .AddSchemaTransformer(WireSchema.TransformAsync)
    .AddDocumentTransformer(WireSchema.FinalizeAsync));

var app = builder.Build();

// WebApplication adds the developer exception page only in Development; elsewhere the
// exception handler writes a problem details response without exception details.
app.UseExceptionHandler();
app.UseStatusCodePages();

app.MapDefaultEndpoints();

// Without a provider only the host probes are exposed (M0); the REST API and the hub exist only with a provider.
if (app.Services.GetRequiredService<GatewayRuntime>().IsConfigured)
{
    app.MapGatewayApi();
    app.MapOpenApi();
    app.MapHub<CommunicationHub>(HubNames.Route);
}

await app.RunAsync().ConfigureAwait(false);
return 0;

/// <summary>Entry point; public so integration tests can host the gateway.</summary>
public partial class Program;
