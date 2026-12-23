var builder = DistributedApplication.CreateBuilder(args);

// Project resource from the ProjectReference (see Moav.AppHost.csproj for why AddProject is kept).
#pragma warning disable CS0618
var gateway = builder.AddProject<Projects.Moav_Gateway>("gateway")
#pragma warning restore CS0618
    .WithEnvironment("Provider__Type", "SyntheticUavA")
    .WithHttpHealthCheck("/health/ready");

builder.AddViteApp("demo", "../../apps/demo")
    .WithNpm(install: false)
    .WithEndpoint("http", endpoint => endpoint.Port = 5173)
    .WithEnvironment("MOAV_GATEWAY_URL", gateway.GetEndpoint("http"))
    .WaitFor(gateway);

builder.Build().Run();
