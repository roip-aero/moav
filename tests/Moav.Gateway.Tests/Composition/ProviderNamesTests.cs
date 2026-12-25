using System.Text.RegularExpressions;

namespace Moav.Gateway.Tests.Composition;

/// <summary>Provider adapters are named only by the composition root.</summary>
public sealed partial class ProviderNamesTests
{
    [Fact]
    public void Provider_type_names_appear_only_in_composition()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "Moav.slnx")))
        {
            directory = directory.Parent;
        }

        Assert.NotNull(directory);
        var gateway = Path.Combine(directory.FullName, "src", "Moav.Gateway");
        var offenders = Directory.EnumerateFiles(gateway, "*.cs", SearchOption.AllDirectories)
            .Select(file => Path.GetRelativePath(gateway, file).Replace('\\', '/'))
            .Where(file => !file.StartsWith("Composition/", StringComparison.Ordinal) &&
                !file.StartsWith("bin/", StringComparison.Ordinal) && !file.StartsWith("obj/", StringComparison.Ordinal))
            .Where(file => ProviderName().IsMatch(File.ReadAllText(Path.Combine(gateway, file))));

        Assert.Empty(offenders);
    }

    [GeneratedRegex(@"SyntheticUav|GroundStation|DemoProvider|BenchmarkProvider|ProviderType\.(Demo|Benchmark)|Moav\.Provider\.(Demo|Benchmark)")]
    private static partial Regex ProviderName();
}
