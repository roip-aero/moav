namespace Moav.Architecture.Tests;

/// <summary>
/// A permitted-reference rule. Projects are identified as "area/Name": the top-level repository folder
/// and the project file name, e.g. "src/Moav.Gateway". A trailing '*' matches any name with that prefix.
/// </summary>
internal sealed record DependencyRule(string Project, string[] AllowedReferences);

/// <summary>
/// The single source of truth for project references, mirroring docs/architecture/overview.md
/// ("Proposed repository") and ADR-001. Rules are matched in order and the first match wins,
/// so specific rules must precede patterns. Every project under src/, providers/ and examples/
/// needs a rule; a new project without one fails the build's architecture tests.
/// </summary>
internal static class DependencyRules
{
    public const string Contracts = "src/Moav.Contracts";
    public const string Domain = "src/Moav.Domain";
    public const string ProviderAbstractions = "src/Moav.Provider.Abstractions";
    public const string Application = "src/Moav.Application";
    public const string InfrastructureSqlite = "src/Moav.Infrastructure.Sqlite";
    public const string ServiceDefaults = "src/Moav.ServiceDefaults";
    public const string Gateway = "src/Moav.Gateway";
    public const string AppHost = "src/Moav.AppHost";
    public const string Client = "src/Moav.Client";
    public const string Simulation = "providers/Moav.Simulation";
    public const string ProviderDemo = "providers/Moav.Provider.Demo";

    /// <summary>Concrete adapters: providers/Moav.Provider.{SyntheticUavA,SyntheticUavB,GroundStation,Demo,Benchmark}.</summary>
    public const string ProviderAdapters = "providers/Moav.Provider.*";

    /// <summary>Consumer examples (examples/Moav.Examples.Bff, examples/dotnet).</summary>
    public const string Examples = "examples/*";

    /// <summary>Top-level folders whose projects must be covered by a rule.</summary>
    public static readonly string[] Areas = ["src", "providers", "examples"];

    public const string ProviderTesting = "src/Moav.Provider.Testing";

    /// <summary>Public package surfaces that must stay free of ASP.NET Core hosting and Aspire.</summary>
    public static readonly string[] HostingFreeProjects = [Contracts, Client, ProviderAbstractions, ProviderTesting];

    /// <summary>The NuGet packages (the only packable projects) and every package reference each may declare.</summary>
    public static readonly IReadOnlyDictionary<string, string[]> PublicPackages = new Dictionary<string, string[]>
    {
        [Contracts] = [],
        [ProviderAbstractions] = [],
        [ProviderTesting] = [],
        [Client] =
        [
            "Microsoft.AspNetCore.SignalR.Client",
            "Microsoft.Extensions.DependencyInjection.Abstractions",
            "Microsoft.Extensions.Logging.Abstractions",
            "Microsoft.Extensions.Options",
        ],
    };

    public static readonly DependencyRule[] Rules =
    [
        // Public contracts: no hosting, provider or persistence references.
        new(Contracts, []),
        new(Domain, [Contracts]),
        new(ProviderAbstractions, [Contracts]),
        // Public conformance checks: provider and contract surfaces only.
        new(ProviderTesting, [ProviderAbstractions, Contracts]),
        new(Application, [Domain, Contracts, ProviderAbstractions]),
        new(InfrastructureSqlite, [Application, Domain, Contracts]),
        // Shared hosting configuration: no domain definitions.
        new(ServiceDefaults, []),
        // Composition root: selects concrete adapters through DI (ADR-001, single gateway process).
        new(Gateway, [ServiceDefaults, Contracts, Domain, Application, ProviderAbstractions, InfrastructureSqlite, ProviderAdapters]),
        // AppHost project references are orchestration resources, not code dependencies.
        new(AppHost, [Gateway, Examples]),
        // NuGet SDK: Contracts only, never gateway implementations.
        new(Client, [Contracts]),
        // Deterministic generator library, independent of the gateway.
        new(Simulation, []),
        // Only Demo composes the other sources.
        new(ProviderDemo, [ProviderAbstractions, Contracts, Simulation, ProviderAdapters]),
        new(ProviderAdapters, [ProviderAbstractions, Contracts, Simulation]),
        // Consumer examples use public package surfaces only.
        new(Examples, [Client, Contracts]),
    ];

    public static DependencyRule? Find(string project) =>
        Rules.FirstOrDefault(rule => Matches(rule.Project, project));

    public static bool Matches(string pattern, string project) =>
        pattern.EndsWith('*')
            ? project.StartsWith(pattern[..^1], StringComparison.Ordinal)
            : string.Equals(pattern, project, StringComparison.Ordinal);
}
