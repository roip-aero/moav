namespace Moav.Architecture.Tests;

/// <summary>Locates the repository and the production project files the rules apply to.</summary>
internal static class Repository
{
    private static readonly Lazy<string> RootPath = new(FindRoot);

    public static string Root => RootPath.Value;

    /// <summary>Repository-relative paths ('/' separators) of every *.csproj under the rule areas.</summary>
    public static IReadOnlyList<string> ProductionProjects() =>
        [.. DependencyRules.Areas
            .Select(area => Path.Combine(Root, area))
            .Where(Directory.Exists)
            .SelectMany(directory => Directory.EnumerateFiles(directory, "*.csproj", SearchOption.AllDirectories))
            .Select(file => ProjectFileChecker.Normalize(Path.GetRelativePath(Root, file)))
            .Where(path => !path.Split('/').Any(part => part is "bin" or "obj" or "node_modules"))
            .Order(StringComparer.Ordinal)];

    public static string Read(string relativePath) => File.ReadAllText(Path.Combine(Root, relativePath));

    private static string FindRoot()
    {
        for (var directory = new DirectoryInfo(AppContext.BaseDirectory); directory is not null; directory = directory.Parent)
        {
            if (File.Exists(Path.Combine(directory.FullName, "Moav.slnx")))
            {
                return directory.FullName;
            }
        }

        throw new DirectoryNotFoundException($"Could not find Moav.slnx in {AppContext.BaseDirectory} or any parent directory.");
    }
}
