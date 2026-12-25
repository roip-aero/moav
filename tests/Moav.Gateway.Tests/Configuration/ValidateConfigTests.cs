using System.Net;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Moav.Contracts.Serialization;
using Moav.Gateway.Composition;
using Moav.Provider.Benchmark;

namespace Moav.Gateway.Tests.Configuration;

/// <summary><c>--validate-config</c> for origins, ceilings, the benchmark profile, paths and catalogs.</summary>
public sealed class ValidateConfigTests : IDisposable
{
    private readonly string root = Directory.CreateTempSubdirectory("moav-validate-").FullName;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public void Dispose() => Directory.Delete(root, recursive: true);

    [Theory]
    [InlineData("None")]
    [InlineData("Demo")]
    [InlineData("SyntheticUavA")]
    [InlineData("SyntheticUavB")]
    [InlineData("GroundStation")]
    [InlineData("Benchmark")]
    public async Task Each_provider_type_is_valid_and_creates_no_database(string type)
    {
        var (code, output) = await ValidateAsync(new()
        {
            ["Provider:Type"] = type,
            ["History:Enabled"] = "true",
            ["Gateway:AllowedOrigins:0"] = "https://console.example.test",
        });

        Assert.True(code == 0, output);
        Assert.Empty(Directory.EnumerateFileSystemEntries(root));
    }

    [Theory]
    [InlineData("Gateway:AllowedOrigins:0", "example.test")]
    [InlineData("Gateway:AllowedOrigins:0", "*")]
    [InlineData("Gateway:AllowedOrigins:0", "https://*.example.test")]
    [InlineData("Gateway:AllowedOrigins:0", "https://example.test/app")]
    [InlineData("Gateway:AllowedOrigins:0", "https://example.test/")]
    [InlineData("Gateway:AllowedOrigins:0", "ftp://example.test")]
    [InlineData("Gateway:AllowedOrigins:0", "")]
    [InlineData("Gateway:AllowedOrigins", "https://example.test")]
    [InlineData("Gateway:MaxEntities", "0")]
    [InlineData("Gateway:MaxEntities", "many")]
    [InlineData("Gateway:MaxEntities", "")]
    [InlineData("Gateway:MaxStreamIdentities", "-1")]
    [InlineData("Gateway:MaxEntites", "5")]
    [InlineData("Ingestion:MaxConnections", "0")]
    [InlineData("Ingestion:MaxConnections", "")]
    public async Task Invalid_settings_exit_one_with_the_option_path(string key, string value)
    {
        var (code, output) = await ValidateAsync(new() { ["Provider:Type"] = "SyntheticUavA", [key] = value });

        Assert.True(code == 1, output);
        Assert.Contains(key, output, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("Benchmark", "Bogus")]
    [InlineData("Benchmark", "7")]
    [InlineData("Benchmark", "")]
    [InlineData("None", "Peak")]
    [InlineData("Demo", "Peak")]
    [InlineData("SyntheticUavA", "Sustained")]
    [InlineData("SyntheticUavB", "Peak")]
    [InlineData("GroundStation", "Peak")]
    public async Task An_unusable_profile_exits_one_with_its_path(string type, string profile)
    {
        var (code, output) = await ValidateAsync(new() { ["Provider:Type"] = type, ["Provider:Profile"] = profile });

        Assert.True(code == 1, output);
        Assert.Contains("Provider:Profile", output, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(null, BenchmarkProfile.Sustained)]
    [InlineData("Sustained", BenchmarkProfile.Sustained)]
    [InlineData("Peak", BenchmarkProfile.Peak)]
    public async Task The_profile_reaches_the_benchmark_options(string? supplied, BenchmarkProfile expected)
    {
        var settings = new Dictionary<string, string?> { ["Provider:Type"] = "Benchmark" };
        if (supplied is not null)
        {
            settings["Provider:Profile"] = supplied;
        }

        var (code, output) = await ValidateAsync(settings);
        Assert.True(code == 0, output);

        var services = new ServiceCollection();
        services.AddSingleton<IConfiguration>(new ConfigurationBuilder().AddInMemoryCollection(settings).Build());
        services.AddGatewayConfiguration();
        await using var provider = services.BuildServiceProvider();
        var options = provider.GetRequiredService<IOptions<ProviderOptions>>().Value;
        Assert.Equal(expected, ProviderComposition.BenchmarkSettings(options).Profile);
    }

    [Theory]
    [InlineData("History:Path")]
    [InlineData("Requests:Path")]
    public async Task A_directory_as_database_path_exits_one_with_the_option_path(string key)
    {
        var (code, output) = await ValidateAsync(new()
        {
            ["Provider:Type"] = "SyntheticUavA",
            ["History:Enabled"] = "true",
            [key] = root,
        });

        Assert.True(code == 1, output);
        Assert.Contains(key, output, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("Gateway:MaxEntities", "1")]
    [InlineData("Gateway:MaxStreamIdentities", "9")]
    public async Task A_catalog_above_a_configured_ceiling_exits_one_naming_it(string key, string value)
    {
        // The fixture declares two entities and ten stream identities.
        var (code, output) = await ValidateAsync(new() { ["Provider:Type"] = "SyntheticUavA", [key] = value });

        Assert.True(code == 1, output);
        Assert.Contains(key, output, StringComparison.Ordinal);
    }

    [Fact]
    public async Task An_invalid_catalog_file_exits_one_with_the_catalog_path_option()
    {
        var catalog = Fixtures.Catalog() with { Revision = " " };
        var path = Path.Combine(root, "catalog.json");
        await File.WriteAllTextAsync(path, System.Text.Json.JsonSerializer.Serialize(catalog, MoavJson.Options), Ct);

        var (code, output) = await ValidateAsync(new() { ["Provider:Type"] = "SyntheticUavA", ["Provider:CatalogPath"] = path });

        Assert.True(code == 1, output);
        Assert.Contains("Provider:CatalogPath", output, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_running_gateway_applies_the_ceiling_and_never_becomes_ready()
    {
        var provider = new ScriptedProvider(Fixtures.Catalog());
        await using var factory = new ScriptedGatewayFactory(provider, new() { ["Gateway:MaxEntities"] = "1" });
        using var client = factory.CreateClient();

        await Eventually.TrueAsync(async () =>
        {
            using var response = await client.GetAsync(new Uri("/health/ready", UriKind.Relative), Ct);
            return response.StatusCode == HttpStatusCode.ServiceUnavailable &&
                (await response.Content.ReadAsStringAsync(Ct)).Contains("catalog invalid", StringComparison.Ordinal);
        }, "readiness to report an invalid catalog", ProviderGatewayFactory.StartupGuard);
        Assert.False(provider.Started);
    }

    // Database paths default into a directory that must stay empty.
    private async Task<(int Code, string Output)> ValidateAsync(Dictionary<string, string?> settings)
    {
        settings.TryAdd("History:Path", Path.Combine(root, "history.sqlite"));
        settings.TryAdd("Requests:Path", Path.Combine(root, "requests.db"));
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(settings).Build();
        using var output = new StringWriter();
        var code = await ConfigValidation.ValidateAsync(configuration, output, cancellationToken: Ct);
        return (code, output.ToString());
    }
}
