using System.Diagnostics;
using System.Formats.Tar;
using System.IO.Compression;
using System.Text;

namespace Moav.Architecture.Tests;

/// <summary>Runs scripts/check-package-metadata.mjs (needs Node.js) against invented package archives.</summary>
public sealed class PackageMetadataTests : IDisposable
{
    private const string Version = "0.1.0";

    private readonly string directory = Directory.CreateTempSubdirectory("moav-packages-").FullName;

    public void Dispose() => Directory.Delete(directory, recursive: true);

    [Fact]
    public async Task Complete_coordinated_artifacts_pass()
    {
        WriteAll();

        var (code, output) = await CheckAsync();

        Assert.True(code == 0, output);
    }

    [Theory]
    [InlineData("Moav.Contracts")]
    [InlineData("Moav.Client")]
    [InlineData("Moav.Provider.Abstractions")]
    [InlineData("Moav.Provider.Testing")]
    public async Task Mismatched_package_version_fails(string id)
    {
        WriteAll();
        WriteNuGet(id, nuspecVersion: "0.2.0");

        await AssertFailureAsync($"{id}: version 0.2.0");
    }

    [Fact]
    public async Task Mismatched_internal_dependency_version_fails()
    {
        WriteAll();
        WriteNuGet("Moav.Client", dependencies: [("Moav.Contracts", "0.0.9")]);

        await AssertFailureAsync("Moav.Client: internal dependency Moav.Contracts 0.0.9");
    }

    [Theory]
    [InlineData("README.md")]
    [InlineData("lib/net10.0/Moav.Contracts.dll")]
    [InlineData("lib/net10.0/Moav.Contracts.xml")]
    public async Task Missing_required_nuget_file_fails(string entry)
    {
        WriteAll();
        WriteNuGet("Moav.Contracts", without: entry);

        await AssertFailureAsync($"Moav.Contracts: missing {entry}");
    }

    [Theory]
    [InlineData("README.md")]
    [InlineData("dist/index.js")]
    [InlineData("dist/index.d.ts")]
    [InlineData("dist/index.js.map")]
    public async Task Missing_required_npm_file_fails(string entry)
    {
        WriteAll();
        WriteNpm(without: entry);

        await AssertFailureAsync(entry);
    }

    [Theory]
    [InlineData("Moav.Gateway")]
    [InlineData("Moav.Infrastructure.Sqlite")]
    [InlineData("Moav.Provider.SyntheticUavA")]
    [InlineData("Microsoft.Data.Sqlite")]
    [InlineData("Aspire.Hosting")]
    [InlineData("Microsoft.Extensions.Hosting")]
    [InlineData("Vendor.Ui")]
    public async Task Forbidden_nuget_dependency_fails(string dependency)
    {
        WriteAll();
        WriteNuGet("Moav.Client", dependencies: [(dependency, Version)]);

        await AssertFailureAsync($"Moav.Client: forbidden dependency {dependency}");
    }

    [Theory]
    [InlineData("\"vue\":\"3.0.0\"", "forbidden dependency vue")]
    [InlineData("\"@microsoft/signalr\":\"workspace:*\"", "workspace-only")]
    public async Task Forbidden_npm_dependency_fails(string dependency, string message)
    {
        WriteAll();
        WriteNpm(dependencies: dependency);

        await AssertFailureAsync(message);
    }

    [Theory]
    [InlineData("lib/net10.0/Moav.Contracts.Tests.dll")]
    [InlineData("content/history.db")]
    [InlineData("content/.env")]
    public async Task Unexpected_nuget_content_fails(string entry)
    {
        WriteAll();
        WriteNuGet("Moav.Contracts", extra: entry);

        await AssertFailureAsync($"Moav.Contracts: unexpected file {entry}");
    }

    [Fact]
    public async Task Unexpected_npm_content_and_broken_imports_fail()
    {
        WriteAll();
        WriteNpm(extra: "test/client.test.ts");
        await AssertFailureAsync("unexpected file test/client.test.ts");

        WriteNpm(script: "export * from './missing.js';");
        await AssertFailureAsync("./missing.js");
    }

    [Fact]
    public async Task Exported_string_constants_are_not_imports()
    {
        WriteAll();
        WriteNpm(script: "export const path = '/hubs/v1';\nexport function kind() { return 'from'; }");

        var (code, output) = await CheckAsync();

        Assert.True(code == 0, output);
    }

    [Fact]
    public async Task Node_engine_floor_must_be_declared()
    {
        WriteAll();
        WriteNpm(engine: ">=22");

        await AssertFailureAsync("engines.node");
    }

    [Fact]
    public async Task Missing_or_additional_artifacts_fail()
    {
        WriteAll();
        File.Delete(Path.Combine(directory, $"Moav.Provider.Testing.{Version}.nupkg"));
        File.WriteAllText(Path.Combine(directory, "Moav.Gateway.0.1.0.nupkg"), "invented");

        var output = await AssertFailureAsync($"missing artifact Moav.Provider.Testing.{Version}.nupkg");

        Assert.Contains("unexpected artifact Moav.Gateway.0.1.0.nupkg", output, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Self_test_passes_for_complete_artifacts_and_leaves_them_unchanged()
    {
        WriteAll();
        var before = Directory.GetFiles(directory).Order().Select(File.ReadAllBytes).ToArray();

        var (code, output) = await CheckAsync("--self-test");

        Assert.True(code == 0, output);
        Assert.Contains("Self-test passed", output, StringComparison.Ordinal);
        Assert.Equal(before, Directory.GetFiles(directory).Order().Select(File.ReadAllBytes));
    }

    [Fact]
    public async Task Self_test_fails_for_invalid_artifacts()
    {
        WriteAll();
        WriteNpm(without: "README.md");

        var (code, output) = await CheckAsync("--self-test");

        Assert.NotEqual(0, code);
        Assert.Contains("missing README.md", output, StringComparison.Ordinal);
    }

    private async Task<string> AssertFailureAsync(string message)
    {
        var (code, output) = await CheckAsync();
        Assert.NotEqual(0, code);
        Assert.Contains(message, output, StringComparison.Ordinal);
        return output;
    }

    private async Task<(int Code, string Output)> CheckAsync(params string[] options)
    {
        var start = new ProcessStartInfo("node") { RedirectStandardOutput = true, RedirectStandardError = true };
        string[] arguments =
        [
            Path.Combine(Repository.Root, "scripts", "check-package-metadata.mjs"), "--input", directory, "--version", Version,
            .. options,
        ];
        foreach (var argument in arguments)
        {
            start.ArgumentList.Add(argument);
        }

        using var process = Process.Start(start)!;
        var output = process.StandardOutput.ReadToEndAsync(TestContext.Current.CancellationToken);
        var error = process.StandardError.ReadToEndAsync(TestContext.Current.CancellationToken);
        await process.WaitForExitAsync(TestContext.Current.CancellationToken);
        return (process.ExitCode, await output + await error);
    }

    private void WriteAll()
    {
        WriteNuGet("Moav.Contracts");
        WriteNuGet("Moav.Provider.Abstractions", dependencies: [("Moav.Contracts", Version)]);
        WriteNuGet("Moav.Provider.Testing", dependencies: [("Moav.Contracts", Version), ("Moav.Provider.Abstractions", Version)]);
        WriteNuGet("Moav.Client", dependencies: [("Moav.Contracts", Version), ("Microsoft.AspNetCore.SignalR.Client", "10.0.0")]);
        WriteNpm();
    }

    private void WriteNuGet(
        string id,
        string nuspecVersion = Version,
        (string Id, string Version)[]? dependencies = null,
        string? without = null,
        string? extra = null)
    {
        var references = string.Concat((dependencies ?? []).Select(d => $"""<dependency id="{d.Id}" version="{d.Version}" />"""));
        var files = new Dictionary<string, string>
        {
            [$"{id}.nuspec"] =
                $"""<package><metadata><id>{id}</id><version>{nuspecVersion}</version><authors>Invented</authors><description>Invented</description><readme>README.md</readme><dependencies><group targetFramework="net10.0">{references}</group></dependencies></metadata></package>""",
            ["[Content_Types].xml"] = "<Types />",
            ["_rels/.rels"] = "<Relationships />",
            ["README.md"] = "# Invented",
            [$"lib/net10.0/{id}.dll"] = "invented",
            [$"lib/net10.0/{id}.xml"] = "<doc />",
        };
        if (without is not null)
        {
            Assert.True(files.Remove(without));
        }

        if (extra is not null)
        {
            files.Add(extra, "invented");
        }

        var path = Path.Combine(directory, $"{id}.{Version}.nupkg");
        File.Delete(path);
        using var zip = ZipFile.Open(path, ZipArchiveMode.Create);
        foreach (var (name, content) in files)
        {
            using var writer = new StreamWriter(zip.CreateEntry(name).Open());
            writer.Write(content);
        }
    }

    private void WriteNpm(
        string? without = null,
        string? extra = null,
        string dependencies = "\"@microsoft/signalr\":\"~10.0.11\"",
        string engine = ">=20",
        string script = "export {};")
    {
        var files = new Dictionary<string, string>
        {
            ["package.json"] =
                $$$"""{"name":"@moav/client","version":"{{{Version}}}","type":"module","engines":{"node":"{{{engine}}}"},"exports":{".":{"types":"./dist/index.d.ts","import":"./dist/index.js"}},"main":"./dist/index.js","types":"./dist/index.d.ts","dependencies":{{{{dependencies}}}}}""",
            ["README.md"] = "# Invented",
            ["CHANGELOG.md"] = "# Invented",
            ["dist/index.js"] = $"{script}\n//# sourceMappingURL=index.js.map\n",
            ["dist/index.js.map"] = """{"version":3,"sources":["../src/index.ts"],"sourcesContent":["export {};"],"mappings":""}""",
            ["dist/index.d.ts"] = "export {};",
        };
        if (without is not null)
        {
            Assert.True(files.Remove(without));
        }

        if (extra is not null)
        {
            files.Add(extra, "invented");
        }

        using var file = File.Create(Path.Combine(directory, $"moav-client-{Version}.tgz"));
        using var gzip = new GZipStream(file, CompressionLevel.Fastest);
        using var tar = new TarWriter(gzip, TarEntryFormat.Ustar);
        foreach (var (name, content) in files)
        {
            tar.WriteEntry(new UstarTarEntry(TarEntryType.RegularFile, $"package/{name}")
            {
                DataStream = new MemoryStream(Encoding.UTF8.GetBytes(content)),
            });
        }
    }
}
