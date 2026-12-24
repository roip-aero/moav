namespace Moav.Architecture.Tests;

public sealed class PackageDependencyTests
{
    private const string Testing = "src/Moav.Provider.Testing/Moav.Provider.Testing.csproj";
    private const string Example = "examples/Moav.Examples.Bff/Moav.Examples.Bff.csproj";

    [Fact]
    public void Repository_packages_follow_the_package_rules()
    {
        var projects = Repository.ProductionProjects();
        Assert.Contains(Testing, projects);
        Assert.Empty(projects.SelectMany(path => ProjectFileChecker.PackageViolations(path, Repository.Read(path))));
        Assert.Equal(
            DependencyRules.PublicPackages.Keys.Order(StringComparer.Ordinal),
            projects.Where(path => Repository.Read(path).Contains("<IsPackable>true</IsPackable>", StringComparison.Ordinal))
                .Select(ProjectFileChecker.Identify).Order(StringComparer.Ordinal));
    }

    [Theory]
    [InlineData("../Moav.Provider.Abstractions/Moav.Provider.Abstractions.csproj", true)]
    [InlineData("../Moav.Contracts/Moav.Contracts.csproj", true)]
    [InlineData("../Moav.Application/Moav.Application.csproj", false)]
    [InlineData("../Moav.Domain/Moav.Domain.csproj", false)]
    [InlineData("../Moav.Client/Moav.Client.csproj", false)]
    [InlineData("../Moav.Gateway/Moav.Gateway.csproj", false)]
    [InlineData("../../providers/Moav.Provider.SyntheticUavA/Moav.Provider.SyntheticUavA.csproj", false)]
    public void Provider_testing_references_only_public_provider_surfaces(string include, bool allowed)
    {
        var violations = ProjectFileChecker.ReferenceViolations(Testing, Project("ProjectReference", include));

        Assert.Equal(allowed, !violations.Any());
    }

    [Theory]
    [InlineData(Testing, "xunit.v3")]
    [InlineData(Testing, "Corvus.Json.Validator")]
    [InlineData("src/Moav.Client/Moav.Client.csproj", "Microsoft.Data.Sqlite")]
    [InlineData("src/Moav.Contracts/Moav.Contracts.csproj", "Vendor.Ui")]
    public void Unlisted_packages_in_public_packages_are_reported(string project, string package)
    {
        var violation = Assert.Single(ProjectFileChecker.PackageViolations(project, Project("PackageReference", package)));

        Assert.Contains(package, violation, StringComparison.Ordinal);
    }

    [Fact]
    public void Testing_library_is_hosting_free()
    {
        var violation = Assert.Single(ProjectFileChecker.HostingViolations(
            Testing, Project("FrameworkReference", "Microsoft.AspNetCore.App")));

        Assert.Contains("Microsoft.AspNetCore.App", violation, StringComparison.Ordinal);
    }

    [Fact]
    public void Only_the_public_packages_are_packable()
    {
        const string xml = "<Project><PropertyGroup><IsPackable>true</IsPackable></PropertyGroup></Project>";

        var violation = Assert.Single(ProjectFileChecker.PackageViolations("src/Moav.Domain/Moav.Domain.csproj", xml));

        Assert.Contains("must not be packable", violation, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("Moav.Client", true)]
    [InlineData("Moav.Provider.Testing", true)]
    [InlineData("Microsoft.Data.Sqlite", true)]
    [InlineData("Moav.Gateway", false)]
    [InlineData("Moav.Infrastructure.Sqlite", false)]
    [InlineData("Moav.Provider.Demo", false)]
    public void Examples_consume_only_public_Moav_packages(string package, bool allowed)
    {
        var violations = ProjectFileChecker.PackageViolations(Example, Project("PackageReference", package));

        Assert.Equal(allowed, !violations.Any());
    }

    [Theory]
    [InlineData("\"@moav/client\": \"0.1.0\"", true)]
    [InlineData("\"vue\": \"^3.0.0\"", true)]
    [InlineData("\"@moav/demo\": \"0.1.0\"", false)]
    [InlineData("\"@moav/client\": \"file:../../packages/client\"", false)]
    [InlineData("\"helper\": \"link:../../apps/demo\"", false)]
    public void TypeScript_examples_consume_only_the_public_client(string dependency, bool allowed)
    {
        var violations = ProjectFileChecker.NpmExampleViolations(
            "examples/typescript/package.json", $"{{\"dependencies\":{{{dependency}}}}}");

        Assert.Equal(allowed, !violations.Any());
    }

    [Fact]
    public void Repository_examples_follow_the_npm_rules()
    {
        var examples = Path.Combine(Repository.Root, "examples");
        var manifests = Directory.Exists(examples)
            ? Directory.EnumerateFiles(examples, "package.json", SearchOption.AllDirectories)
                .Where(file => !file.Contains("node_modules", StringComparison.Ordinal))
            : [];

        Assert.Empty(manifests.SelectMany(file => ProjectFileChecker.NpmExampleViolations(file, File.ReadAllText(file))));
    }

    private static string Project(string item, string include) =>
        $"""<Project Sdk="Microsoft.NET.Sdk"><ItemGroup><{item} Include="{include}" /></ItemGroup></Project>""";
}
