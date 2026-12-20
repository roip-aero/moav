var builder = DistributedApplication.CreateBuilder(args);

// Project resource from the ProjectReference (see Moav.AppHost.csproj for why AddProject is kept).
// Readiness reports Unhealthy until a provider is composed (M1); the dashboard shows that state.
#pragma warning disable CS0618
builder.AddProject<Projects.Moav_Gateway>("gateway")
#pragma warning restore CS0618
    .WithHttpHealthCheck("/health/ready");

builder.Build().Run();
