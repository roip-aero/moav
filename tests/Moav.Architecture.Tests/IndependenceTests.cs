using System.Text.RegularExpressions;
using System.Xml.Linq;

namespace Moav.Architecture.Tests;

/// <summary>SIM-02: synthetic UAV B is implemented independently of UAV A and of the declarative generators.</summary>
public sealed partial class IndependenceTests
{
    private const string Folder = "providers/Moav.Provider.SyntheticUavB";

    [Fact]
    public void Uav_b_is_independent_of_uav_a_and_the_generators()
    {
        var directory = Path.Combine(Repository.Root, Folder);
        var files = Directory.Exists(directory)
            ? Directory.EnumerateFiles(directory, "*", SearchOption.AllDirectories)
                .Select(file => ProjectFileChecker.Normalize(Path.GetRelativePath(Repository.Root, file)))
                .Where(path => !path.Split('/').Any(part => part is "bin" or "obj"))
            : [];

        var violations = files.SelectMany(path => Violations(path, () => Repository.Read(path))).ToArray();

        Assert.True(violations.Length == 0, string.Join(Environment.NewLine, violations));
    }

    [Theory]
    [InlineData("B.csproj", """<Project><ItemGroup><ProjectReference Include="..\Moav.Provider.SyntheticUavA\Moav.Provider.SyntheticUavA.csproj" /></ItemGroup></Project>""")]
    [InlineData("B.csproj", """<Project><ItemGroup><Using Include="Moav.Simulation.Generators" /></ItemGroup></Project>""")]
    [InlineData("B.cs", "using Moav.Simulation.Generators;")]
    [InlineData("B.cs", "global::Moav.Simulation.Generators.DatasetGenerator? generator;")]
    [InlineData("B.cs", "using Moav.Simulation;\nGenerators.DatasetGenerator? generator;")]
    public void Dependencies_on_a_or_the_generators_are_reported(string file, string content)
    {
        Assert.Single(Violations($"{Folder}/{file}", () => content));
    }

    [Theory]
    [InlineData("B.csproj", """<Project><ItemGroup><ProjectReference Include="..\Moav.Simulation\Moav.Simulation.csproj" /></ItemGroup></Project>""")]
    [InlineData("B.cs", "using Moav.Simulation.Anomalies;\nusing Moav.Simulation.Control;")]
    public void Anomaly_and_control_primitives_are_permitted(string file, string content)
    {
        Assert.Empty(Violations($"{Folder}/{file}", () => content));
    }

    [Fact]
    public void Simulation_has_no_project_references()
    {
        var xml = Repository.Read("providers/Moav.Simulation/Moav.Simulation.csproj");

        Assert.DoesNotContain(XDocument.Parse(xml).Descendants(), e => e.Name.LocalName == "ProjectReference");
    }

    private static IEnumerable<string> Violations(string path, Func<string> read)
    {
        var extension = Path.GetExtension(path);
        if (extension is not (".cs" or ".csproj" or ".props" or ".targets"))
        {
            yield break;
        }

        var content = read();
        if (extension != ".cs" && XDocument.Parse(content).Descendants()
            .Where(e => e.Name.LocalName == "ProjectReference")
            .Any(e => ((string?)e.Attribute("Include"))?.Contains("Moav.Provider.SyntheticUavA", StringComparison.OrdinalIgnoreCase) == true))
        {
            yield return $"{path} must not reference Moav.Provider.SyntheticUavA.";
        }

        if (GeneratorsNamespace().IsMatch(content)
            || (content.Contains("using Moav.Simulation;", StringComparison.Ordinal) && PartialGenerators().IsMatch(content)))
        {
            yield return $"{path} must not use the Moav.Simulation.Generators namespace.";
        }
    }

    [GeneratedRegex(@"\bSimulation\s*\.\s*Generators\b")]
    private static partial Regex GeneratorsNamespace();

    [GeneratedRegex(@"(?<![\w.])Generators\s*\.")]
    private static partial Regex PartialGenerators();
}
