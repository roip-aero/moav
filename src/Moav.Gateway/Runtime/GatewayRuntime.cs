using System.Security.Cryptography;
using Microsoft.Extensions.Options;
using Moav.Application.Catalog;
using Moav.Application.Ingestion;
using Moav.Application.Live;
using Moav.Gateway.Composition;

namespace Moav.Gateway.Runtime;

/// <summary>Lifecycle state of the provider-backed core.</summary>
internal enum RuntimeStatus
{
    /// <summary>No provider is configured; only host probes are served.</summary>
    NotConfigured,

    /// <summary>Provider initializing, catalog loading or provider starting.</summary>
    Starting,

    /// <summary>Catalog validated and provider started.</summary>
    Ready,

    /// <summary>The provider catalog failed validation. Fatal until restart.</summary>
    CatalogInvalid,

    /// <summary>Startup or a background loop failed. Cached state stays readable.</summary>
    Faulted,

    /// <summary>Shutdown in progress.</summary>
    Stopping,

    /// <summary>Shut down.</summary>
    Stopped,
}

/// <summary>The validated catalog and its current state, available once the catalog has compiled.</summary>
/// <param name="Catalog">Compiled catalog.</param>
/// <param name="Live">Current state and live subscription routing.</param>
/// <param name="Processor">The single ordered processor.</param>
internal sealed record RuntimeData(CompiledCatalog Catalog, LiveState Live, IngestionProcessor Processor);

/// <summary>
/// Process-wide gateway state: the runtime session identity, the composed adapter instance, the compiled catalog with its
/// current state, and the lifecycle status that drives readiness. Mutated only by <see cref="ProviderHostedService"/>.
/// </summary>
internal sealed class GatewayRuntime
{
    private readonly Lock gate = new();
    private RuntimeStatus status;
    private string statusDetail;
    private volatile RuntimeData? data;

    public GatewayRuntime(IOptions<ProviderOptions> providerOptions)
    {
        ArgumentNullException.ThrowIfNull(providerOptions);
        var options = providerOptions.Value;
        GatewaySessionId = NewSessionId();
        IsConfigured = options.Type != ProviderType.None;
        AdapterInstanceId = IsConfigured ? options.ResolvedInstanceId : null;
        status = IsConfigured ? RuntimeStatus.Starting : RuntimeStatus.NotConfigured;
        statusDetail = IsConfigured ? "provider starting" : "no provider configured";
    }

    /// <summary>Identity of this gateway runtime, generated once per process.</summary>
    public string GatewaySessionId { get; }

    /// <summary>Configured adapter instance, or null when no provider is configured.</summary>
    public string? AdapterInstanceId { get; }

    /// <summary>True when a provider is configured.</summary>
    public bool IsConfigured { get; }

    /// <summary>Catalog and state, or null before the catalog compiled (or when it never will).</summary>
    public RuntimeData? Data => data;

    internal volatile ComposedProvider? Provider;

    internal event Action? HealthChanged;

    internal event Action<Moav.Provider.Abstractions.ProviderHealthSnapshot>? SourcesChanged;

    internal void NotifyHealthChanged(object? sender, Moav.Provider.Abstractions.ProviderHealthSnapshot snapshot)
    {
        SourcesChanged?.Invoke(snapshot);
        HealthChanged?.Invoke();
    }

    /// <summary>True once the provider has been released during shutdown.</summary>
    public bool ProviderReleased { get; private set; }

    /// <summary>Current status and its human-readable detail.</summary>
    public (RuntimeStatus Status, string Detail) Status
    {
        get
        {
            lock (gate)
            {
                return (status, statusDetail);
            }
        }
    }

    /// <summary>True while new subscriptions may be accepted.</summary>
    public bool AcceptsSubscriptions
    {
        get
        {
            lock (gate)
            {
                return data is not null && status is RuntimeStatus.Ready;
            }
        }
    }

    internal void Publish(RuntimeData published)
    {
        ArgumentNullException.ThrowIfNull(published);
        data = published;
    }

    internal void MarkReady(string detail) => Transition(RuntimeStatus.Ready, detail, from: [RuntimeStatus.Starting]);

    internal void MarkCatalogInvalid() => Transition(RuntimeStatus.CatalogInvalid, "catalog invalid", from: [RuntimeStatus.Starting]);

    /// <summary>Flips readiness to unhealthy after a failure, unless shutdown is already in progress.</summary>
    internal void MarkFaulted(string reason) => Transition(RuntimeStatus.Faulted, reason, from: [RuntimeStatus.Starting, RuntimeStatus.Ready]);

    internal void MarkStopping()
    {
        lock (gate)
        {
            if (status != RuntimeStatus.NotConfigured)
            {
                status = RuntimeStatus.Stopping;
                statusDetail = "stopping";
            }
        }
    }

    internal void MarkStopped(bool providerReleased)
    {
        lock (gate)
        {
            ProviderReleased = providerReleased;
            if (status != RuntimeStatus.NotConfigured)
            {
                status = RuntimeStatus.Stopped;
                statusDetail = "stopped";
            }
        }
    }

    private static string NewSessionId() => "gw-" + Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(6));

    private void Transition(RuntimeStatus next, string detail, RuntimeStatus[] from)
    {
        lock (gate)
        {
            if (Array.IndexOf(from, status) >= 0)
            {
                status = next;
                statusDetail = detail;
            }
        }
    }
}
