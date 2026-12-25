using Moav.Provider.Abstractions;
using Moav.Provider.SyntheticUavA;

namespace Moav.Gateway.Composition;

/// <summary>The ports of the one composed provider adapter.</summary>
/// <param name="Metadata">Catalog source.</param>
/// <param name="Reports">Report stream.</param>
/// <param name="Lifecycle">Initialize, start, stop and release.</param>
internal sealed record ComposedProvider(IMetadataProvider Metadata, IReportSource Reports, IProviderLifecycle Lifecycle)
{
    internal IProviderHealth? Health { get; init; } = Lifecycle as IProviderHealth;
    internal IProviderDiagnostics? Diagnostics { get; init; } = Lifecycle as IProviderDiagnostics;
    internal ISyntheticSessions? Sessions { get; init; } = Lifecycle as ISyntheticSessions;

    /// <summary>Optional operation port; null for a read-only provider.</summary>
    internal IOperationExecutor? Operations { get; init; }
}

/// <summary>Creates the configured provider adapter. Replaceable in tests; production uses <see cref="ProviderComposition"/>.</summary>
internal interface IProviderFactory
{
    /// <summary>Creates the configured provider, or null when <see cref="ProviderType.None"/> is configured.</summary>
    ComposedProvider? Create(ProviderOptions options, TimeProvider time);
}

/// <summary>
/// The single composition switch on <see cref="ProviderOptions.Type"/>. Provider-specific types appear only here; the rest of
/// the gateway works with the provider ports and discovers sources, entities and signals from the catalog.
/// </summary>
internal sealed class ProviderComposition : IProviderFactory
{
    private sealed class SingleSession(SyntheticUavAProvider provider) : ISyntheticSessions
    {
        public long? ConfirmedGeneration(string providerId, string sourceSessionId) =>
            provider.CurrentSessionId == sourceSessionId && provider.Current.Sources[0].ProviderId == providerId ? 1 : null;
    }

    /// <inheritdoc />
    ComposedProvider? IProviderFactory.Create(ProviderOptions options, TimeProvider time) => Create(options, time);

    /// <summary>Creates the configured provider, or null when <see cref="ProviderType.None"/> is configured.</summary>
    public static ComposedProvider? Create(ProviderOptions options, TimeProvider time)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(time);
        switch (options.Type)
        {
            case ProviderType.None:
                return null;
            case ProviderType.SyntheticUavA:
                var settings = new SyntheticUavAOptions { IntervalMs = options.IntervalMs, CatalogPath = options.CatalogPath };
                if (options.Seed is { } seed)
                {
                    settings.Seed = seed;
                }

                if (options.BufferCapacity is { } capacity)
                {
                    settings.BufferCapacity = capacity;
                }

                try
                {
                    var provider = new SyntheticUavAProvider(settings, time);
                    return new ComposedProvider(provider, provider, provider)
                    {
                        Operations = provider,
                        // The host starts this adapter once per gateway runtime.
                        Sessions = new SingleSession(provider)
                    };
                }
                catch (Exception ex) when (settings.CatalogPath is not null &&
                    ex is IOException or UnauthorizedAccessException or System.Text.Json.JsonException or InvalidOperationException or ArgumentException)
                {
                    throw new InvalidOperationException($"Provider:CatalogPath could not load the synthetic catalog: {ex.Message}", ex);
                }
            default:
                throw new InvalidOperationException($"{ProviderOptions.SectionName}:{nameof(ProviderOptions.Type)} '{options.Type}' is not supported.");
        }
    }
}
