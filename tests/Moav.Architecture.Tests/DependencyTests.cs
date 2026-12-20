namespace Moav.Architecture.Tests;

public sealed class DependencyTests
{
    private const string Msbuild2003 = "http://schemas.microsoft.com/developer/msbuild/2003";

    [Fact]
    public void Repository_root_contains_the_known_projects()
    {
        Assert.True(File.Exists(Path.Combine(Repository.Root, "Moav.slnx")));
        var projects = Repository.ProductionProjects();
        Assert.Contains("src/Moav.Contracts/Moav.Contracts.csproj", projects);
        Assert.Contains("src/Moav.Gateway/Moav.Gateway.csproj", projects);
        Assert.DoesNotContain(projects, path => path.StartsWith("tests/", StringComparison.Ordinal));
    }

    [Fact]
    public void Production_projects_follow_the_reference_rules()
    {
        AssertNone(Repository.ProductionProjects()
            .SelectMany(path => ProjectFileChecker.ReferenceViolations(path, Repository.Read(path))));
    }

    [Fact]
    public void Public_contract_packages_have_no_hosting_dependencies()
    {
        AssertNone(Repository.ProductionProjects()
            .SelectMany(path => ProjectFileChecker.HostingViolations(path, Repository.Read(path))));
    }

    [Fact]
    public void Contracts_referencing_gateway_is_a_violation()
    {
        var xml = Project(@"..\Moav.Gateway\Moav.Gateway.csproj");

        var violation = Assert.Single(ProjectFileChecker.ReferenceViolations("src/Moav.Contracts/Moav.Contracts.csproj", xml));

        Assert.StartsWith("src/Moav.Contracts must not reference src/Moav.Gateway", violation, StringComparison.Ordinal);
        Assert.Contains("Allowed references: none.", violation, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("Moav.Gateway")]
    [InlineData("Moav.Application")]
    [InlineData("Moav.Domain")]
    [InlineData("Moav.Infrastructure.Sqlite")]
    [InlineData("Moav.ServiceDefaults")]
    [InlineData("Moav.Client")]
    public void Providers_never_reference_gateway_internals(string target)
    {
        var xml = Project($"../../src/{target}/{target}.csproj");

        foreach (var provider in new[] { "Moav.Provider.SyntheticUavA", "Moav.Provider.Demo", "Moav.Simulation" })
        {
            var violation = Assert.Single(ProjectFileChecker.ReferenceViolations($"providers/{provider}/{provider}.csproj", xml));
            Assert.StartsWith($"providers/{provider} must not reference src/{target} ", violation, StringComparison.Ordinal);
        }
    }

    [Fact]
    public void Conditional_references_in_the_msbuild_namespace_are_checked()
    {
        const string xml = $"""
            <Project xmlns="{Msbuild2003}">
              <ItemGroup Condition="'$(Configuration)' == 'Debug'">
                <ProjectReference Include="..\..\src\Moav.Application\Moav.Application.csproj" />
              </ItemGroup>
            </Project>
            """;

        var violation = Assert.Single(ProjectFileChecker.ReferenceViolations("providers/Moav.Provider.SyntheticUavA/Moav.Provider.SyntheticUavA.csproj", xml));

        Assert.Contains("must not reference src/Moav.Application", violation, StringComparison.Ordinal);
    }

    [Fact]
    public void Only_demo_may_compose_other_adapters()
    {
        var xml = Project("../Moav.Provider.SyntheticUavB/Moav.Provider.SyntheticUavB.csproj");

        Assert.Empty(ProjectFileChecker.ReferenceViolations("providers/Moav.Provider.Demo/Moav.Provider.Demo.csproj", xml));
        var violation = Assert.Single(ProjectFileChecker.ReferenceViolations("providers/Moav.Provider.SyntheticUavA/Moav.Provider.SyntheticUavA.csproj", xml));
        Assert.Contains("must not reference providers/Moav.Provider.SyntheticUavB", violation, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("src/Moav.Gateway/Moav.Gateway.csproj", @"..\..\providers\Moav.Provider.SyntheticUavA\Moav.Provider.SyntheticUavA.csproj")]
    [InlineData("src/Moav.Gateway/Moav.Gateway.csproj", "../Moav.Application/Moav.Application.csproj;../Moav.ServiceDefaults/Moav.ServiceDefaults.csproj")]
    [InlineData("src/Moav.Gateway/Moav.Gateway.csproj", "../Moav.Infrastructure.Sqlite/Moav.Infrastructure.Sqlite.csproj")]
    [InlineData("src/Moav.Application/Moav.Application.csproj", @".\..\Moav.Domain\Moav.Domain.csproj")]
    [InlineData("src/Moav.Infrastructure.Sqlite/Moav.Infrastructure.Sqlite.csproj", "../Moav.Application/Moav.Application.csproj")]
    [InlineData("src/Moav.AppHost/Moav.AppHost.csproj", @"..\Moav.Gateway\Moav.Gateway.csproj")]
    [InlineData("src/Moav.AppHost/Moav.AppHost.csproj", @"..\..\examples\Moav.Examples.Bff\Moav.Examples.Bff.csproj")]
    [InlineData("src/Moav.Client/Moav.Client.csproj", "../Moav.Contracts/Moav.Contracts.csproj")]
    [InlineData("providers/Moav.Provider.SyntheticUavA/Moav.Provider.SyntheticUavA.csproj", @"..\Moav.Simulation\Moav.Simulation.csproj")]
    [InlineData("providers/Moav.Provider.Benchmark/Moav.Provider.Benchmark.csproj", "../../src/Moav.Provider.Abstractions/Moav.Provider.Abstractions.csproj")]
    [InlineData("examples/Moav.Examples.Bff/Moav.Examples.Bff.csproj", "../../src/Moav.Client/Moav.Client.csproj")]
    public void Permitted_references_pass_with_either_separator(string project, string include)
    {
        Assert.Empty(ProjectFileChecker.ReferenceViolations(project, Project(include)));
        Assert.Empty(ProjectFileChecker.ReferenceViolations(project.Replace('/', '\\'), Project(include.Replace('\\', '/'))));
    }

    [Theory]
    [InlineData("src/Moav.Client/Moav.Client.csproj", "../Moav.Gateway/Moav.Gateway.csproj", "src/Moav.Gateway")]
    [InlineData("src/Moav.Domain/Moav.Domain.csproj", "../Moav.Application/Moav.Application.csproj", "src/Moav.Application")]
    [InlineData("src/Moav.Provider.Abstractions/Moav.Provider.Abstractions.csproj", "../Moav.Domain/Moav.Domain.csproj", "src/Moav.Domain")]
    [InlineData("src/Moav.Application/Moav.Application.csproj", "../Moav.Infrastructure.Sqlite/Moav.Infrastructure.Sqlite.csproj", "src/Moav.Infrastructure.Sqlite")]
    [InlineData("src/Moav.ServiceDefaults/Moav.ServiceDefaults.csproj", "../Moav.Contracts/Moav.Contracts.csproj", "src/Moav.Contracts")]
    [InlineData("src/Moav.Gateway/Moav.Gateway.csproj", "../../providers/Moav.Simulation/Moav.Simulation.csproj", "providers/Moav.Simulation")]
    [InlineData("src/Moav.Gateway/Moav.Gateway.csproj", "../../tests/Moav.Contracts.Tests/Moav.Contracts.Tests.csproj", "tests/Moav.Contracts.Tests")]
    [InlineData("src/Moav.AppHost/Moav.AppHost.csproj", "../../providers/Moav.Provider.Demo/Moav.Provider.Demo.csproj", "providers/Moav.Provider.Demo")]
    [InlineData("examples/Moav.Examples.Bff/Moav.Examples.Bff.csproj", "../../src/Moav.Gateway/Moav.Gateway.csproj", "src/Moav.Gateway")]
    public void Forbidden_references_are_reported(string project, string include, string target)
    {
        var violation = Assert.Single(ProjectFileChecker.ReferenceViolations(project, Project(include)));

        Assert.Contains($" must not reference {target} ", violation, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("src/Moav.Unclassified/Moav.Unclassified.csproj", "src/Moav.Unclassified")]
    [InlineData(@"providers\Moav.Tools\Moav.Tools.csproj", "providers/Moav.Tools")]
    public void Unknown_project_is_reported_even_without_references(string project, string id)
    {
        var violation = Assert.Single(ProjectFileChecker.ReferenceViolations(project, "<Project />"));

        Assert.StartsWith($"Unknown project '{id}'", violation, StringComparison.Ordinal);
        Assert.Contains("Add a rule", violation, StringComparison.Ordinal);
        Assert.Contains("DependencyRules.cs", violation, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("$(RepoRoot)src/Moav.Domain/Moav.Domain.csproj")]
    [InlineData("../*/*.csproj")]
    [InlineData("../../../Elsewhere/Elsewhere.csproj")]
    [InlineData(@"C:\Elsewhere\Elsewhere.csproj")]
    [InlineData("/opt/Elsewhere/Elsewhere.csproj")]
    public void Unresolvable_references_are_reported(string include)
    {
        var violation = Assert.Single(ProjectFileChecker.ReferenceViolations("src/Moav.Gateway/Moav.Gateway.csproj", Project(include)));

        Assert.Contains("cannot be resolved statically", violation, StringComparison.Ordinal);
    }

    [Fact]
    public void Rule_table_is_consistent()
    {
        var projects = DependencyRules.Rules.Select(rule => rule.Project).ToArray();
        Assert.Equal(projects.Length, projects.Distinct(StringComparer.Ordinal).Count());

        foreach (var rule in DependencyRules.Rules)
        {
            Assert.Contains(rule.Project.Split('/')[0], DependencyRules.Areas);
            foreach (var allowed in rule.AllowedReferences)
            {
                Assert.True(
                    projects.Any(project => project == allowed || DependencyRules.Matches(project, allowed)),
                    $"{rule.Project} allows {allowed}, which no rule describes.");
            }
        }
    }

    [Theory]
    [InlineData("src/Moav.Contracts/Moav.Contracts.csproj", """<Project Sdk="Microsoft.NET.Sdk"><ItemGroup><FrameworkReference Include="Microsoft.AspNetCore.App" /></ItemGroup></Project>""", "Microsoft.AspNetCore.App")]
    [InlineData("src/Moav.Contracts/Moav.Contracts.csproj", """<Project Sdk="Microsoft.NET.Sdk.Web" />""", "Microsoft.NET.Sdk.Web")]
    [InlineData("src/Moav.Provider.Abstractions/Moav.Provider.Abstractions.csproj", """<Project Sdk="Microsoft.NET.Sdk"><ItemGroup><PackageReference Include="Aspire.Hosting" /></ItemGroup></Project>""", "Aspire.Hosting")]
    [InlineData("src/Moav.Client/Moav.Client.csproj", """<Project Sdk="Microsoft.NET.Sdk"><ItemGroup><PackageReference Include="Microsoft.AspNetCore.SignalR.Core" /></ItemGroup></Project>""", "Microsoft.AspNetCore.SignalR.Core")]
    [InlineData("src/Moav.Client/Moav.Client.csproj", """<Project Sdk="Microsoft.NET.Sdk"><ItemGroup><PackageReference Include="Microsoft.Extensions.Hosting" /></ItemGroup></Project>""", "Microsoft.Extensions.Hosting")]
    [InlineData("src/Moav.Client/Moav.Client.csproj", """<Project Sdk="Microsoft.NET.Sdk"><ItemGroup><PackageReference Include="OpenTelemetry.Extensions.Hosting" /></ItemGroup></Project>""", "OpenTelemetry.Extensions.Hosting")]
    public void Hosting_dependencies_in_public_contract_packages_are_reported(string project, string xml, string offender)
    {
        var violation = Assert.Single(ProjectFileChecker.HostingViolations(project, xml));

        Assert.Contains(offender, violation, StringComparison.Ordinal);
    }

    [Fact]
    public void Client_side_packages_are_allowed_in_the_sdk_and_other_projects_are_not_hosting_checked()
    {
        const string client = """
            <Project Sdk="Microsoft.NET.Sdk">
              <ItemGroup>
                <PackageReference Include="Microsoft.AspNetCore.SignalR.Client" />
                <PackageReference Include="Microsoft.AspNetCore.SignalR.Protocols.Json" />
                <PackageReference Include="Microsoft.Extensions.Hosting.Abstractions" />
                <PackageReference Include="Microsoft.Extensions.Http" />
              </ItemGroup>
            </Project>
            """;
        const string serviceDefaults = """
            <Project Sdk="Microsoft.NET.Sdk">
              <ItemGroup>
                <FrameworkReference Include="Microsoft.AspNetCore.App" />
              </ItemGroup>
            </Project>
            """;

        Assert.Empty(ProjectFileChecker.HostingViolations("src/Moav.Client/Moav.Client.csproj", client));
        Assert.Empty(ProjectFileChecker.HostingViolations("src/Moav.ServiceDefaults/Moav.ServiceDefaults.csproj", serviceDefaults));
    }

    private static void AssertNone(IEnumerable<string> violations)
    {
        var all = violations.ToArray();
        if (all.Length > 0)
        {
            Assert.Fail($"{all.Length} architecture violation(s):{Environment.NewLine}{string.Join(Environment.NewLine, all)}");
        }
    }

    private static string Project(string include) =>
        $"""
        <Project Sdk="Microsoft.NET.Sdk">
          <ItemGroup>
            <ProjectReference Include="{include}" />
          </ItemGroup>
        </Project>
        """;
}
