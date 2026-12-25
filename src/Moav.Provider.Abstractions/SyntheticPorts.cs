namespace Moav.Provider.Abstractions;

/// <summary>Optional authority for synthetic session ordering.</summary>
public interface ISyntheticSessions
{
    /// <summary>Returns the confirmed generation for this origin and session, or null if unknown.</summary>
    long? ConfirmedGeneration(string providerId, string sourceSessionId);
}

/// <summary>Optional synthetic production counters, independent of gateway classification.</summary>
public interface IProviderDiagnostics
{
    /// <summary>Returns a snapshot with one entry per origin and no report data.</summary>
    IReadOnlyList<SyntheticCounts> GetCounts();
}

/// <summary>Cumulative synthetic production counts for a single origin.</summary>
public sealed record SyntheticCounts(string ProviderId, long Attempted, long Suppressed, long Emitted,
    long Duplicate, long Delayed, long Malformed);

/// <summary>Semantic operation capabilities advertised by synthetic sources.</summary>
public static class SimulationCapabilities
{
    /// <summary>Pause capability.</summary>
    public const string Pause = "simulation.pause";

    /// <summary>Resume capability.</summary>
    public const string Resume = "simulation.resume";

    /// <summary>Step capability.</summary>
    public const string Step = "simulation.step";

    /// <summary>Reset capability.</summary>
    public const string Reset = "simulation.reset";

    /// <summary>Speed capability.</summary>
    public const string Speed = "simulation.speed";

    /// <summary>Scenario capability.</summary>
    public const string Scenario = "simulation.scenario";

    /// <summary>Sample capability.</summary>
    public const string Sample = "simulation.sample";

    /// <summary>Statistics capability.</summary>
    public const string Statistics = "simulation.statistics";
}
