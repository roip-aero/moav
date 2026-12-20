using Moav.Contracts.Serialization;

namespace Moav.Provider.Abstractions;

/// <summary>Connectivity states of a source (operations.md "Configuration and startup" step 4).</summary>
public enum SourceConnectivity
{
    /// <summary>Preparing resources.</summary>
    Initializing,

    /// <summary>Establishing the source connection.</summary>
    Connecting,

    /// <summary>Connected and able to produce.</summary>
    Connected,

    /// <summary>Connected with reduced function.</summary>
    Degraded,

    /// <summary>Recovering a lost connection.</summary>
    Reconnecting,

    /// <summary>Failed; not recovering automatically.</summary>
    Faulted,

    /// <summary>Shutting down.</summary>
    Stopping,

    /// <summary>Stopped.</summary>
    Stopped,
}

/// <summary>Activity of a source, tracked separately from connectivity.</summary>
public enum SourceActivity
{
    /// <summary>Producing observations.</summary>
    Active,

    /// <summary>Intentionally paused.</summary>
    Paused,

    /// <summary>Unexpectedly silent.</summary>
    Silent,

    /// <summary>Producing with reduced function.</summary>
    Degraded,

    /// <summary>Not available.</summary>
    Unavailable,
}

/// <summary>Health of one source.</summary>
/// <param name="ProviderId">Source providerId.</param>
/// <param name="Connectivity">Connectivity state.</param>
/// <param name="Activity">Activity state.</param>
/// <param name="ReasonCode">Stable reason for the latest transition, if any.</param>
/// <param name="ChangedAt">Time of the latest transition.</param>
public sealed record SourceHealth(
    string ProviderId,
    SourceConnectivity Connectivity,
    SourceActivity Activity,
    string? ReasonCode,
    DateTimeOffset ChangedAt);

/// <summary>Health of every source exposed by a provider.</summary>
public sealed record ProviderHealthSnapshot(IReadOnlyList<SourceHealth> Sources)
{
    /// <summary>Immutable snapshot.</summary>
    public IReadOnlyList<SourceHealth> Sources { get; init => field = Snapshot.List(value); } = Snapshot.List(Sources);
}
