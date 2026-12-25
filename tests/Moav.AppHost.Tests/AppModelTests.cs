using Aspire.Hosting.Testing;

namespace Moav.AppHost.Tests;

/// <summary>Which resources the configuration selects. Nothing is started.</summary>
public sealed class AppModelTests
{
    [Fact]
    public async Task By_default_the_gateway_and_demo_run_without_the_bff()
    {
        var names = await ResourcesAsync();

        Assert.Contains("gateway", names);
        Assert.Contains("demo", names);
        Assert.DoesNotContain("bff", names);
    }

    [Fact]
    public async Task Configuration_adds_the_bff_and_removes_the_demo()
    {
        var names = await ResourcesAsync("--Bff:Enabled=true", "--Demo:Enabled=false");

        Assert.Contains("gateway", names);
        Assert.Contains("bff", names);
        Assert.DoesNotContain("demo", names);
    }

    private static async Task<string[]> ResourcesAsync(params string[] args)
    {
        await using var builder = await DistributedApplicationTestingBuilder
            .CreateAsync<Projects.Moav_AppHost>(args, TestContext.Current.CancellationToken);
        return [.. builder.Resources.Select(resource => resource.Name)];
    }
}
