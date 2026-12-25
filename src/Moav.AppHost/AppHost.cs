using Microsoft.Extensions.Configuration;

var builder = DistributedApplication.CreateBuilder(args);

// Bff:Enabled (off) adds the reference BFF. Demo:Enabled (on) runs the Vue app, which needs npm ci.
var bffEnabled = builder.Configuration.GetValue("Bff:Enabled", false);
var demoEnabled = builder.Configuration.GetValue("Demo:Enabled", true);

// Project resources from the ProjectReferences (see Moav.AppHost.csproj for why AddProject is kept).
#pragma warning disable CS0618
var gateway = builder.AddProject<Projects.Moav_Gateway>("gateway")
    .WithEnvironment("Provider__Type", "SyntheticUavA")
    .WithHttpHealthCheck("/health/ready");

if (bffEnabled)
{
    // The BFF collects the gateway's recorded history.
    gateway.WithEnvironment("History__Enabled", "true");

    // No WaitFor: the BFF starts without its upstream and reports the state itself.
    builder.AddProject<Projects.Moav_Examples_Bff>("bff")
        .WithHttpEndpoint(port: 5090)
        .WithEnvironment("Bff__Gateways__0__Name", "primary")
        .WithEnvironment("Bff__Gateways__0__BaseAddress", ReferenceExpression.Create($"{gateway.GetEndpoint("http")}/"))
        .WithHttpHealthCheck("/health/ready");
}
#pragma warning restore CS0618

if (demoEnabled)
{
    builder.AddViteApp("demo", "../../apps/demo")
        .WithNpm(install: false)
        .WithEndpoint("http", endpoint => endpoint.Port = 5173)
        .WithEnvironment("MOAV_GATEWAY_URL", gateway.GetEndpoint("http"))
        .WaitFor(gateway);
}

builder.Build().Run();
