using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Moav.Gateway.Composition;

namespace Moav.Gateway.Tests.Configuration;

/// <summary>Runs alone: it sets process-wide environment variables that every other host would read.</summary>
[CollectionDefinition(Name, DisableParallelization = true)]
public sealed class EnvironmentVariableGroup
{
    public const string Name = "Environment variables";
}

/// <summary>
/// appsettings.json &lt; appsettings.{Environment}.json &lt; environment variables with double underscores &lt; command line
/// (operations.md "Configuration and startup"), read through the host's own configuration.
/// </summary>
[Collection(EnvironmentVariableGroup.Name)]
public sealed class PrecedenceTests : IDisposable
{
    private static readonly string[] Variables =
    [
        "Provider__Seed", "Provider__IntervalMs", "History__Capacity", "History__BatchSize", "Requests__Workers", "Requests__MaximumPending",
    ];

    private readonly string root = Directory.CreateTempSubdirectory("moav-precedence-").FullName;
    private readonly Dictionary<string, string?> previous = Variables.ToDictionary(v => v, Environment.GetEnvironmentVariable);

    public PrecedenceTests()
    {
        // Each setting is supplied by one more source than the last: its name says which source must win.
        File.WriteAllText(Path.Combine(root, "appsettings.json"), """
            {
              "Provider": { "Type": "SyntheticUavA", "InstanceId": "from-base", "BufferCapacity": 11, "Seed": 11, "IntervalMs": 11 },
              "History": { "RetentionMinutes": 11, "MaxAttempts": 11, "Capacity": 11, "BatchSize": 11 },
              "Requests": { "RetentionHours": 31, "MaintenanceBatchSize": 11, "Workers": 11, "MaximumPending": 11 }
            }
            """);
        File.WriteAllText(Path.Combine(root, "appsettings.Staging.json"), """
            {
              "Provider": { "BufferCapacity": 22, "Seed": 22, "IntervalMs": 22 },
              "History": { "MaxAttempts": 22, "Capacity": 22, "BatchSize": 22 },
              "Requests": { "MaintenanceBatchSize": 22, "Workers": 22, "MaximumPending": 22 }
            }
            """);
        foreach (var variable in Variables)
        {
            Environment.SetEnvironmentVariable(variable, "33");
        }
    }

    public void Dispose()
    {
        foreach (var (variable, value) in previous)
        {
            Environment.SetEnvironmentVariable(variable, value);
        }

        Directory.Delete(root, recursive: true);
    }

    [Fact]
    public async Task Each_later_source_overrides_the_earlier_ones()
    {
        var builder = WebApplication.CreateBuilder(
        [
            "--contentRoot", root, "--environment", "Staging",
            "--Provider:IntervalMs", "44", "--History:BatchSize", "44", "--Requests:MaximumPending", "44",
        ]);
        builder.Services.AddGatewayConfiguration();
        await using var app = builder.Build();

        var provider = app.Services.GetRequiredService<IOptions<ProviderOptions>>().Value;
        Assert.Equal("from-base", provider.InstanceId);
        Assert.Equal((22, 33, 44), (provider.BufferCapacity, provider.Seed, provider.IntervalMs));

        var history = app.Services.GetRequiredService<IOptions<HistoryOptions>>().Value;
        Assert.Equal((11, 22, 33, 44), (history.RetentionMinutes, history.MaxAttempts, history.Capacity, history.BatchSize));

        var requests = app.Services.GetRequiredService<IOptions<RequestOptions>>().Value;
        Assert.Equal((31, 22, 33, 44),
            (requests.RetentionHours, requests.MaintenanceBatchSize, requests.Workers, requests.MaximumPending));
    }
}
