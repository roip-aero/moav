using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Moav.Gateway.Composition;

namespace Moav.Gateway.Tests;

/// <summary><c>--validate-config</c>: options and catalog preparation without serving or ingesting.</summary>
public sealed class ConfigValidationTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Missing_catalog_file_reports_the_option_path_and_exits_one()
    {
        using var root = new ContentRoot("""{"Provider":{"Type":"SyntheticUavA"}}""");
        var result = await RunAsync("--contentRoot", root.Path, "--Provider:CatalogPath", Path.Combine(root.Path, "missing.json"));

        Assert.Equal(1, result.Code);
        Assert.Contains("Provider:CatalogPath", result.Output, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Catalog_path_from_appsettings_can_be_overridden_on_the_command_line()
    {
        using var root = new ContentRoot("""{"Provider":{"Type":"SyntheticUavA"}}""");
        string WriteCatalog(string revision)
        {
            var path = Path.Combine(root.Path, revision + ".json");
            File.WriteAllText(path, System.Text.Json.JsonSerializer.Serialize(
                Fixtures.Catalog() with { Revision = revision }, Moav.Contracts.Serialization.MoavJson.Options));
            return path;
        }

        File.WriteAllText(Path.Combine(root.Path, "appsettings.json"), System.Text.Json.JsonSerializer.Serialize(
            new { Provider = new { Type = "SyntheticUavA", CatalogPath = WriteCatalog("settings-r1") } }));
        var settings = await RunAsync("--contentRoot", root.Path);
        Assert.Equal(0, settings.Code);
        Assert.Contains("settings-r1", settings.Output, StringComparison.Ordinal);

        var command = await RunAsync("--contentRoot", root.Path, "--Provider:CatalogPath", WriteCatalog("command-r2"));
        Assert.Equal(0, command.Code);
        Assert.Contains("command-r2", command.Output, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Explicit_json_null_fails_config_validation_with_the_option_path()
    {
        using var root = new ContentRoot("""{"Provider":{"Type":"SyntheticUavA","IntervalMs":null}}""");

        var (code, output) = await RunAsync("--contentRoot", root.Path);

        Assert.Equal(1, code);
        Assert.Contains("Provider:IntervalMs", output, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Explicit_json_null_fails_normal_startup_with_the_option_path()
    {
        using var root = new ContentRoot("""{"Provider":{"Type":"SyntheticUavA","IntervalMs":null}}""");
        var builder = WebApplication.CreateBuilder(["--contentRoot", root.Path]);
        builder.WebHost.UseTestServer();
        builder.Services.AddGatewayCore();
        await using var app = builder.Build();

        var error = await Assert.ThrowsAnyAsync<Exception>(() => app.StartAsync(Ct));

        Assert.Contains("Provider:IntervalMs", error.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public void Switch_is_recognized()
    {
        Assert.True(ConfigValidation.IsRequested(["--urls", "http://127.0.0.1:0", "--validate-config"]));
        Assert.False(ConfigValidation.IsRequested(["--urls", "http://127.0.0.1:0"]));
    }

    [Fact]
    public async Task Valid_synthetic_configuration_prepares_the_catalog_and_exits_zero()
    {
        var (code, output) = await ValidateAsync(new() { ["Provider:Type"] = "SyntheticUavA", ["Provider:IntervalMs"] = "100" });

        Assert.Equal(0, code);
        Assert.Contains("Configuration valid", output, StringComparison.Ordinal);
        Assert.Contains("demo-a-r1", output, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("None", "no provider configured")]
    [InlineData("Demo", "(demo.combined)")]
    [InlineData("SyntheticUavA", "(synthetic-uav-a)")]
    [InlineData("SyntheticUavB", "demo-b-r1")]
    [InlineData("GroundStation", "demo-station-r1")]
    [InlineData("Benchmark", "5000 signal(s)")]
    public async Task Every_provider_type_is_a_valid_configuration(string type, string expected)
    {
        var (code, output) = await ValidateAsync(new() { ["Provider:Type"] = type });

        Assert.True(code == 0, output);
        Assert.Contains(expected, output, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("SyntheticUavA", "Fixture", "demo-a-r1")]
    [InlineData("SyntheticUavA", "Simulation", "demo-a-sim-r1")]
    [InlineData("Demo", "Simulation", "(demo.combined)")]
    public async Task Dataset_selects_the_catalog_of_a(string type, string dataset, string expected)
    {
        var (code, output) = await ValidateAsync(new() { ["Provider:Type"] = type, ["Provider:Dataset"] = dataset });

        Assert.True(code == 0, output);
        Assert.Contains(expected, output, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("Demo", "Provider:Type", "99")]
    [InlineData("Demo", "Provider:Type", "")]
    [InlineData("Demo", "Provider:InstanceId", "Not Valid")]
    [InlineData("Demo", "Provider:Dataset", "Fixture")]
    [InlineData("SyntheticUavA", "Provider:Dataset", "Bogus")]
    [InlineData("SyntheticUavA", "Provider:Dataset", "7")]
    [InlineData("SyntheticUavA", "Provider:Dataset", "")]
    [InlineData("Demo", "Provider:CatalogPath", "catalog.json")]
    [InlineData("GroundStation", "Provider:CatalogPath", "catalog.json")]
    [InlineData("Benchmark", "Provider:CatalogPath", "catalog.json")]
    [InlineData("SyntheticUavB", "Provider:CatalogPath", "missing.json")]
    [InlineData("SyntheticUavB", "Provider:IntervalMs", "0")]
    [InlineData("GroundStation", "Provider:BufferCapacity", "0")]
    [InlineData("Benchmark", "Provider:BufferCapacity", "10001")]
    public async Task Bad_values_of_a_provider_type_exit_one_with_the_option_path(string type, string key, string value)
    {
        var settings = new Dictionary<string, string?> { ["Provider:Type"] = type };
        settings[key] = value;

        var (code, output) = await ValidateAsync(settings);

        Assert.Equal(1, code);
        Assert.Contains(key, output, StringComparison.Ordinal);
    }

    [Fact]
    public async Task No_provider_is_a_valid_configuration()
    {
        var (code, output) = await ValidateAsync([]);

        Assert.Equal(0, code);
        Assert.Contains("no provider configured", output, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("Provider:IntervalMs", "0", "Provider:IntervalMs")]
    [InlineData("Provider:InstanceId", "Not Valid", "Provider:InstanceId")]
    [InlineData("Provider:Type", "Bogus", "Provider:Type")]
    [InlineData("Ingestion:ChannelCapacity", "0", "Ingestion:ChannelCapacity")]
    public async Task Invalid_options_exit_one_with_the_option_path(string key, string value, string path)
    {
        var (code, output) = await ValidateAsync(new() { ["Provider:Type"] = "SyntheticUavA", [key] = value });

        Assert.Equal(1, code);
        Assert.Contains("Configuration invalid", output, StringComparison.Ordinal);
        Assert.Contains(path, output, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Invalid_catalog_exits_one_and_never_starts_the_provider()
    {
        var catalog = Fixtures.Catalog();
        var broken = catalog with { Signals = [.. catalog.Signals, catalog.Signals[0] with { Id = "a.extra", ValuePath = "/readings/z" }] };
        var provider = new ScriptedProvider(broken);

        var (code, output) = await ValidateAsync(new() { ["Provider:Type"] = "SyntheticUavA" }, provider);

        Assert.Equal(1, code);
        Assert.Contains("Catalog:", output, StringComparison.Ordinal);
        Assert.Contains("a.extra", output, StringComparison.Ordinal);
        Assert.False(provider.Started);
        Assert.True(provider.Released);
    }

    [Fact]
    public async Task Valid_catalog_releases_the_provider_without_starting_it()
    {
        var provider = new ScriptedProvider(Fixtures.Catalog());

        var (code, _) = await ValidateAsync(new() { ["Provider:Type"] = "SyntheticUavA" }, provider);

        Assert.Equal(0, code);
        Assert.True(provider.Initialized);
        Assert.False(provider.Started);
        Assert.True(provider.Released);
    }

    [Fact]
    public async Task Host_configuration_applies_the_environment_specific_settings()
    {
        using var root = new ContentRoot(
            """{"Provider":{"Type":"None"}}""",
            ("Development", """{"Provider":{"Type":"SyntheticUavA","IntervalMs":0}}"""));

        var (production, productionOutput) = await RunAsync("--contentRoot", root.Path, "--environment", "Production");
        Assert.Equal(0, production);
        Assert.Contains("Environment: Production", productionOutput, StringComparison.Ordinal);

        var (development, developmentOutput) = await RunAsync("--contentRoot", root.Path, "--environment", "Development");
        Assert.Equal(1, development);
        Assert.Contains("Environment: Development", developmentOutput, StringComparison.Ordinal);
        Assert.Contains("Provider:IntervalMs", developmentOutput, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Command_line_overrides_apply_over_appsettings()
    {
        using var root = new ContentRoot(
            """{"Provider":{"Type":"None"}}""",
            ("Development", """{"Provider":{"Type":"SyntheticUavA","IntervalMs":0}}"""));

        var (fixedUp, output) = await RunAsync("--contentRoot", root.Path, "--environment", "Development", "--Provider:IntervalMs", "100", ConfigValidation.Switch);
        Assert.True(fixedUp == 0, output);
        Assert.Contains("Configuration valid", output, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("""{"Provider":{"Type":"SyntheticUavA",}""", null)]
    [InlineData("""{"Provider":{"Type":"None"}}""", """{"Provider": [""")]
    public async Task Malformed_configuration_exits_one(string appsettings, string? development)
    {
        using var root = development is null ? new ContentRoot(appsettings) : new ContentRoot(appsettings, ("Development", development));

        var (code, output) = await RunAsync("--contentRoot", root.Path, "--environment", "Development");

        Assert.Equal(1, code);
        Assert.Contains("Configuration could not be loaded", output, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("Provider:IntervalMs")]
    [InlineData("Provider:BufferCapacity")]
    [InlineData("Provider:Seed")]
    [InlineData("Ingestion:SubscriptionQueueCapacity")]
    public async Task Present_but_empty_values_are_rejected_with_their_path(string key)
    {
        var (code, output) = await ValidateAsync(new() { ["Provider:Type"] = "SyntheticUavA", [key] = string.Empty });

        Assert.Equal(1, code);
        Assert.Contains(key, output, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Empty_command_line_values_are_rejected_by_the_host_configuration()
    {
        using var root = new ContentRoot("""{"Provider":{"Type":"SyntheticUavA"}}""");

        var (code, output) = await RunAsync("--contentRoot", root.Path, "--Provider:IntervalMs=", "--Provider:Seed=");

        Assert.Equal(1, code);
        Assert.Contains("Provider:IntervalMs is present but empty", output, StringComparison.Ordinal);
        Assert.Contains("Provider:Seed is present but empty", output, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("Provider:IntervalMs")]
    [InlineData("Provider:BufferCapacity")]
    [InlineData("Provider:Seed")]
    public async Task Present_but_empty_values_fail_normal_startup_with_their_path(string key)
    {
        await using var factory = new ScriptedGatewayFactory(new ScriptedProvider(Fixtures.Catalog()), new() { [key] = string.Empty });

        var error = Assert.ThrowsAny<Exception>(() => factory.Server);

        Assert.Contains(key, error.ToString(), StringComparison.Ordinal);
    }

    private static async Task<(int Code, string Output)> RunAsync(params string[] args)
    {
        using var output = new StringWriter();
        var code = await ConfigValidation.RunAsync([ConfigValidation.Switch, .. args], output);
        return (code, output.ToString());
    }

    private sealed class ContentRoot : IDisposable
    {
        public ContentRoot(string appsettings, params (string Environment, string Json)[] environments)
        {
            Path = Directory.CreateTempSubdirectory("moav-config-").FullName;
            File.WriteAllText(System.IO.Path.Combine(Path, "appsettings.json"), appsettings);
            foreach (var (environment, json) in environments)
            {
                File.WriteAllText(System.IO.Path.Combine(Path, $"appsettings.{environment}.json"), json);
            }
        }

        public string Path { get; }

        public void Dispose() => Directory.Delete(Path, recursive: true);
    }

    private static async Task<(int Code, string Output)> ValidateAsync(Dictionary<string, string?> settings, ScriptedProvider? provider = null)
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(settings).Build();
        using var output = new StringWriter();
        var code = await ConfigValidation.ValidateAsync(
            configuration,
            output,
            provider is null ? null : services => services.AddSingleton<IProviderFactory>(new ScriptedProviderFactory(provider)),
            Ct);
        return (code, output.ToString());
    }
}
