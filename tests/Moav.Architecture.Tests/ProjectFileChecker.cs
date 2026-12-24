using System.Text.Json;
using System.Xml.Linq;

namespace Moav.Architecture.Tests;

/// <summary>
/// Checks project files as plain XML (no MSBuild evaluation). Every ProjectReference counts,
/// including those in conditional item groups, because a condition can be true in some build.
/// </summary>
internal static class ProjectFileChecker
{
    private const string RuleSource =
        "tests/Moav.Architecture.Tests/DependencyRules.cs (docs/architecture/overview.md, \"Proposed repository\")";

    /// <summary>Returns "area/Name" for a repository-relative project path, e.g. "src/Moav.Gateway".</summary>
    public static string Identify(string relativePath)
    {
        var path = Normalize(relativePath);
        var area = path.Split('/')[0];
        return $"{area}/{Path.GetFileNameWithoutExtension(path)}";
    }

    public static IEnumerable<string> ReferenceViolations(string relativePath, string xml)
    {
        var path = Normalize(relativePath);
        var project = Identify(path);
        var rule = DependencyRules.Find(project);
        if (rule is null)
        {
            yield return
                $"Unknown project '{project}' ({path}) has no dependency rule. " +
                $"Add a rule with its permitted references to {RuleSource}.";
            yield break;
        }

        foreach (var include in Items(XDocument.Parse(xml), "ProjectReference"))
        {
            var target = Resolve(path, include);
            if (target is null)
            {
                yield return
                    $"{project} has ProjectReference '{include}' that cannot be resolved statically. " +
                    "Use a relative path inside the repository without MSBuild properties or wildcards.";
                continue;
            }

            var targetProject = Identify(target);
            if (!rule.AllowedReferences.Any(allowed => DependencyRules.Matches(allowed, targetProject)))
            {
                var allowedList = rule.AllowedReferences.Length == 0 ? "none" : string.Join(", ", rule.AllowedReferences);
                yield return
                    $"{project} must not reference {targetProject} ('{include}'). " +
                    $"Allowed references: {allowedList}. Rules: {RuleSource}.";
            }
        }
    }

    /// <summary>
    /// Public packages declare only listed package references, nothing else is packable, and examples use no Moav
    /// package other than the public ones.
    /// </summary>
    public static IEnumerable<string> PackageViolations(string relativePath, string xml)
    {
        var project = Identify(relativePath);
        var document = XDocument.Parse(xml);
        var packages = Items(document, "PackageReference").ToArray();
        if (DependencyRules.PublicPackages.TryGetValue(project, out var allowed))
        {
            foreach (var package in packages.Except(allowed, StringComparer.OrdinalIgnoreCase))
            {
                yield return $"{project} is a public package and must not reference package {package}. Rules: {RuleSource}.";
            }

            yield break;
        }

        if (document.Descendants().Any(e => e.Name.LocalName == "IsPackable" &&
            string.Equals(e.Value.Trim(), "true", StringComparison.OrdinalIgnoreCase)))
        {
            yield return $"{project} must not be packable. Rules: {RuleSource}.";
        }

        if (DependencyRules.Matches(DependencyRules.Examples, project))
        {
            var published = DependencyRules.PublicPackages.Keys.Select(key => key.Split('/')[1]).ToArray();
            foreach (var package in packages.Where(name =>
                name.StartsWith("Moav.", StringComparison.OrdinalIgnoreCase) &&
                !published.Contains(name, StringComparer.OrdinalIgnoreCase)))
            {
                yield return $"{project} is an example and must not reference non-public package {package}.";
            }
        }
    }

    /// <summary>TypeScript examples use the published client, never another workspace package or a source path.</summary>
    public static IEnumerable<string> NpmExampleViolations(string path, string json)
    {
        using var document = JsonDocument.Parse(json);
        foreach (var section in new[] { "dependencies", "devDependencies", "peerDependencies", "optionalDependencies" })
        {
            if (!document.RootElement.TryGetProperty(section, out var dependencies))
            {
                continue;
            }

            foreach (var dependency in dependencies.EnumerateObject())
            {
                var spec = dependency.Value.GetString() ?? string.Empty;
                if ((dependency.Name.StartsWith("@moav/", StringComparison.Ordinal) && dependency.Name != "@moav/client") ||
                    spec.StartsWith("file:", StringComparison.Ordinal) ||
                    spec.StartsWith("link:", StringComparison.Ordinal) ||
                    spec.StartsWith("workspace:", StringComparison.Ordinal))
                {
                    yield return $"{path} must not depend on {dependency.Name} ({spec}).";
                }
            }
        }
    }

    /// <summary>Public contract packages must not pull in ASP.NET Core hosting or Aspire.</summary>
    public static IEnumerable<string> HostingViolations(string relativePath, string xml)
    {
        var project = Identify(relativePath);
        if (!DependencyRules.HostingFreeProjects.Contains(project, StringComparer.Ordinal))
        {
            yield break;
        }

        var document = XDocument.Parse(xml);
        var sdks = Attributes(document, "Project", "Sdk")
            .Concat(Attributes(document, "Sdk", "Name"))
            .Concat(Attributes(document, "Import", "Sdk"))
            .SelectMany(Split)
            .Select(sdk => sdk.Split('/')[0]);
        foreach (var sdk in sdks.Where(sdk => !string.Equals(sdk, "Microsoft.NET.Sdk", StringComparison.OrdinalIgnoreCase)))
        {
            yield return $"{project} is a public contract package and must use Microsoft.NET.Sdk, not {sdk}.";
        }

        foreach (var framework in Items(document, "FrameworkReference")
            .Where(name => !string.Equals(name, "Microsoft.NETCore.App", StringComparison.OrdinalIgnoreCase)))
        {
            yield return $"{project} is a public contract package and must not reference shared framework {framework}.";
        }

        foreach (var package in Items(document, "PackageReference").Where(IsHostingPackage))
        {
            yield return $"{project} is a public contract package and must not reference hosting package {package}.";
        }
    }

    /// <summary>
    /// ASP.NET Core server, Aspire and hosting/telemetry wiring packages. Client-side ASP.NET Core packages
    /// (e.g. Microsoft.AspNetCore.SignalR.Client and its protocol packages) are allowed for the SDK.
    /// </summary>
    public static bool IsHostingPackage(string package)
    {
        if (package.StartsWith("Aspire.", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        if (package.StartsWith("Microsoft.AspNetCore.", StringComparison.OrdinalIgnoreCase))
        {
            var clientSide =
                package.EndsWith(".Client", StringComparison.OrdinalIgnoreCase) ||
                package.StartsWith("Microsoft.AspNetCore.SignalR.Protocols.", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(package, "Microsoft.AspNetCore.SignalR.Common", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(package, "Microsoft.AspNetCore.Http.Connections.Common", StringComparison.OrdinalIgnoreCase);
            return !clientSide;
        }

        string[] hosting =
        [
            "Microsoft.Extensions.Hosting",
            "Microsoft.Extensions.ServiceDiscovery",
            "OpenTelemetry.Extensions.Hosting",
            "OpenTelemetry.Instrumentation.AspNetCore",
        ];
        return hosting.Any(name =>
            string.Equals(package, name, StringComparison.OrdinalIgnoreCase) ||
            (package.StartsWith(name + ".", StringComparison.OrdinalIgnoreCase) &&
             !package.EndsWith(".Abstractions", StringComparison.OrdinalIgnoreCase)));
    }

    /// <summary>
    /// Resolves a ProjectReference include against the referencing project's directory and returns the
    /// repository-relative path with '/' separators, or null when it is not statically resolvable.
    /// </summary>
    public static string? Resolve(string projectPath, string include)
    {
        var reference = Normalize(include);
        if (reference.Length == 0 ||
            reference.Contains("$(", StringComparison.Ordinal) ||
            reference.Contains('*', StringComparison.Ordinal) ||
            reference.Contains(':', StringComparison.Ordinal) ||
            reference.StartsWith('/') ||
            Path.IsPathRooted(reference))
        {
            return null;
        }

        var segments = new List<string>(Normalize(projectPath).Split('/').SkipLast(1));
        foreach (var segment in reference.Split('/'))
        {
            if (segment is "" or ".")
            {
                continue;
            }

            if (segment == "..")
            {
                if (segments.Count == 0)
                {
                    return null;
                }

                segments.RemoveAt(segments.Count - 1);
                continue;
            }

            segments.Add(segment);
        }

        return segments.Count < 2 ? null : string.Join('/', segments);
    }

    public static string Normalize(string path) => path.Trim().Replace('\\', '/');

    private static IEnumerable<string> Items(XDocument document, string itemType) =>
        Attributes(document, itemType, "Include").SelectMany(Split);

    private static IEnumerable<string> Attributes(XDocument document, string element, string attribute) =>
        document.Descendants()
            .Where(e => e.Name.LocalName == element)
            .Select(e => (string?)e.Attribute(attribute))
            .OfType<string>();

    private static string[] Split(string value) =>
        value.Split(';', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
}
