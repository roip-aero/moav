using Moav.Provider.Abstractions;

namespace Moav.Provider.Testing;

/// <summary>
/// One fresh, not yet initialized provider instance seen through its public ports, plus the way to make it produce.
/// Disposing releases the lifecycle port.
/// </summary>
/// <param name="Metadata">Catalog port.</param>
/// <param name="Reports">Report stream port.</param>
/// <param name="Lifecycle">Lifecycle port.</param>
/// <param name="Health">Health port.</param>
public sealed record ProviderUnderTest(
    IMetadataProvider Metadata,
    IReportSource Reports,
    IProviderLifecycle Lifecycle,
    IProviderHealth Health) : IAsyncDisposable
{
    /// <summary>
    /// Makes a started provider produce one tick, for example by advancing a fake clock. The default does nothing, which
    /// suits a provider that produces on its own.
    /// </summary>
    public Func<CancellationToken, Task> Advance { get; init; } = _ => Task.CompletedTask;

    /// <summary>Reports produced by one tick.</summary>
    public int ReportsPerTick { get; init; } = 1;

    /// <summary>Initializes and starts the provider.</summary>
    public async Task StartAsync(CancellationToken cancellationToken)
    {
        await Lifecycle.InitializeAsync(cancellationToken).ConfigureAwait(false);
        await Lifecycle.StartAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Advances one tick and reads its reports.</summary>
    /// <exception cref="TimeoutException">The tick or a read did not finish within <paramref name="timeout"/>.</exception>
    /// <exception cref="InvalidOperationException">The stream ended.</exception>
    public async Task<IncomingReport[]> TickAsync(
        IAsyncEnumerator<IncomingReport> reader, TimeSpan timeout, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(reader);
        await Advance(cancellationToken).WaitAsync(timeout, cancellationToken).ConfigureAwait(false);
        var batch = new IncomingReport[ReportsPerTick];
        for (var i = 0; i < batch.Length; i++)
        {
            if (!await reader.MoveNextAsync().AsTask().WaitAsync(timeout, cancellationToken).ConfigureAwait(false))
            {
                throw new InvalidOperationException("The report stream ended while reports were expected.");
            }

            batch[i] = reader.Current;
        }

        return batch;
    }

    /// <inheritdoc />
    public ValueTask DisposeAsync() => Lifecycle.DisposeAsync();
}
