var builder = DistributedApplication.CreateBuilder(args);

// Project resource from the ProjectReference (see Moav.AppHost.csproj for why AddProject is kept).
#pragma warning disable CS0618
var gateway = builder.AddProject<Projects.Moav_Gateway>("gateway")
#pragma warning restore CS0618
    .WithEnvironment("Provider__Type", "SyntheticUavA")
    .WithHttpHealthCheck("/health/ready");

// Keep the dashboard link and Vite's listener on the same port even if another demo is running.
var demo = OperatingSystem.IsWindows()
    ? builder.AddExecutable("demo", "cmd.exe", "../../apps/demo", "/c", "npm", "run", "dev", "--", "--strictPort")
    : builder.AddExecutable("demo", "npm", "../../apps/demo", "run", "dev", "--", "--strictPort");
demo.WithEnvironment("MOAV_GATEWAY_URL", gateway.GetEndpoint("http"))
    .WithHttpEndpoint(port: 5173, isProxied: false)
    .WaitFor(gateway);

builder.Build().Run();
