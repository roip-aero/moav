namespace Moav.Provider.Abstractions;

/// <summary>Loads a consistent revision of descriptors, supported entities and optional capabilities.</summary>
public interface IMetadataProvider
{
    /// <summary>Loads the provider catalog. Called once at startup; catalogs change only on restart.</summary>
    ValueTask<ProviderCatalog> LoadCatalogAsync(CancellationToken cancellationToken);
}

/// <summary>Stream of immutable reports. Transport parsing and provider buffers stay behind this port.</summary>
public interface IReportSource
{
    /// <summary>
    /// Reads reports until <paramref name="cancellationToken"/> is cancelled or the provider stops. The gateway is the single
    /// reader. Implementations must complete promptly on cancellation and slow down (not drop) when the reader applies backpressure.
    /// </summary>
    IAsyncEnumerable<IncomingReport> ReadAsync(CancellationToken cancellationToken);
}

/// <summary>Initialize, start, stop and release provider resources, each with cancellation.</summary>
/// <remarks>
/// The gateway calls <see cref="StopAsync"/> then <see cref="ReleaseAsync"/> within its shutdown deadline (15 s by default).
/// <see cref="IAsyncDisposable.DisposeAsync"/> is an idempotent fallback equivalent to <c>ReleaseAsync(CancellationToken.None)</c>
/// for callers that only hold the disposable.
/// </remarks>
public interface IProviderLifecycle : IAsyncDisposable
{
    /// <summary>Prepares resources. Called once before <see cref="StartAsync"/>.</summary>
    Task InitializeAsync(CancellationToken cancellationToken);

    /// <summary>Starts production. Idempotent.</summary>
    Task StartAsync(CancellationToken cancellationToken);

    /// <summary>Stops production and completes pending reads, including after initialization before the first start. Idempotent. Reports already yielded remain valid.</summary>
    Task StopAsync(CancellationToken cancellationToken);

    /// <summary>
    /// Releases connections, timers and buffers. Idempotent. When <paramref name="cancellationToken"/> is cancelled the
    /// implementation must abandon remaining graceful work, release what it can synchronously and complete promptly,
    /// throwing <see cref="OperationCanceledException"/> if graceful release was cut short.
    /// </summary>
    Task ReleaseAsync(CancellationToken cancellationToken);
}

/// <summary>Exposes per-source connectivity, activity, reason codes and transitions.</summary>
public interface IProviderHealth
{
    /// <summary>Current health of every source exposed by the provider.</summary>
    ProviderHealthSnapshot Current { get; }

    /// <summary>Raised after any source transition. Handlers must not block.</summary>
    event EventHandler<ProviderHealthSnapshot>? HealthChanged;
}
