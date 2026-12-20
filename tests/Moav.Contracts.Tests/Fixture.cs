using System.Text.Json;

namespace Moav.Contracts.Tests;

/// <summary>Loads the shared, language-neutral a.overview fixture copied next to the test assembly.</summary>
internal static class Fixture
{
    private static readonly string Root = Path.Combine(AppContext.BaseDirectory, "fixtures", "a-overview");

    public static string Read(string relativePath) => File.ReadAllText(Path.Combine(Root, relativePath));

    public static JsonDocument Parse(string relativePath) => JsonDocument.Parse(Read(relativePath));

    public static IEnumerable<string> ReportNames(string prefix) =>
        Directory.EnumerateFiles(Path.Combine(Root, "reports"), prefix + "*.json")
            .Select(Path.GetFileNameWithoutExtension)
            .OfType<string>()
            .Order(StringComparer.Ordinal);
}
