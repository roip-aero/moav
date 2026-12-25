using Moav.Contracts.Errors;
using Moav.Contracts.Requests;
using Moav.Provider.Abstractions;

namespace Moav.Provider.Demo;

public enum DemoRole { UavA, UavB, Station }

/// <summary>The ports of one composed source. The optional ports default to what the lifecycle object implements.</summary>
public sealed record DemoSource(DemoRole Role, IMetadataProvider Metadata, IReportSource Stream,
    IProviderLifecycle Lifecycle, IProviderHealth Health)
{
    /// <summary>Operation port; required when the source's catalog declares operations.</summary>
    public IOperationExecutor? Operations { get; init; } = Lifecycle as IOperationExecutor;

    /// <summary>Session generation authority of this source only.</summary>
    public ISyntheticSessions? Sessions { get; init; } = Lifecycle as ISyntheticSessions;

    /// <summary>Production counters of this source only.</summary>
    public IProviderDiagnostics? Diagnostics { get; init; } = Lifecycle as IProviderDiagnostics;
}

/// <summary>
/// The fixed combined adapter (ADR-004): one catalog of three origins, a fair merge of their reports, and operations,
/// session generations, health and diagnostics routed to the owning origin only. Nothing is broadcast.
/// </summary>
public sealed class DemoProvider : IMetadataProvider, IProviderLifecycle, IReportSource, IProviderHealth,
    IOperationExecutor, ISyntheticSessions, IProviderDiagnostics
{
    private readonly DemoSource[] sources;
    private readonly TimeProvider clock;
    private readonly SourceHealth?[] faults = new SourceHealth?[3];
    private readonly int capacity;
    private volatile ProviderCatalog? catalog;
    private volatile FairMerge merge;
    private readonly Lock startGate = new();
    private Task starting = Task.CompletedTask;
    private enum State { ReadyToStart, Started, Stopping, Stopped, Released }
    private State state;
    private readonly SemaphoreSlim lifecycle = new(1, 1);

    private async Task SerializeAsync(Func<CancellationToken, Task> action, CancellationToken token)
    {
        await lifecycle.WaitAsync(token).ConfigureAwait(false);
        try
        {
            await action(token).ConfigureAwait(false);
        }
        finally
        {
            lifecycle.Release();
        }
    }

    public DemoProvider(IEnumerable<DemoSource> inputs, int capacity = 16, TimeProvider? clock = null)
    {
        ArgumentNullException.ThrowIfNull(inputs);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(capacity);
        this.capacity = capacity;
        this.clock = clock ?? TimeProvider.System;
        sources = inputs.OrderBy(s => s.Role).ToArray();
        if (!sources.Select(s => s.Role).SequenceEqual(Enum.GetValues<DemoRole>()))
        {
            throw new ArgumentException("Expected one UAV A, one UAV B and one station.", nameof(inputs));
        }

        merge = new(capacity);
        foreach (var source in sources)
        {
            source.Health.HealthChanged += OnHealthChanged;
        }
    }

    public event EventHandler<ProviderHealthSnapshot>? HealthChanged;

    public ProviderHealthSnapshot Current => new([.. sources.Select((s, i) =>
        Volatile.Read(ref faults[i]) ?? ReadHealth(s, i))]);

    private SourceHealth ReadHealth(DemoSource source, int index)
    {
        var origin = catalog?.Sources[index].ProviderId;
        if (source.Health.Current?.Sources is [{ } health] && (origin is null || health.ProviderId == origin))
        {
            return health;
        }

        return new(origin ?? source.Role.ToString(), SourceConnectivity.Faulted,
            SourceActivity.Unavailable, "invalidHealth", clock.GetUtcNow());
    }

    public bool IsDegraded => Current.Sources.Any(s => s.Connectivity != SourceConnectivity.Connected ||
        s.Activity is not (SourceActivity.Active or SourceActivity.Paused));

    private void OnHealthChanged(object? sender, ProviderHealthSnapshot snapshot) =>
        HealthChanged?.Invoke(this, Current);

    private void OnStreamFault(int index, string? reason)
    {
        var origin = catalog!.Sources[index].ProviderId;
        Volatile.Write(ref faults[index], reason is null ? null : new SourceHealth(origin, SourceConnectivity.Faulted,
            SourceActivity.Unavailable, reason, clock.GetUtcNow()));
        HealthChanged?.Invoke(this, Current);
    }

    public async ValueTask<ProviderCatalog> LoadCatalogAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (catalog is { } published)
        {
            return published;
        }

        var loaded = await CombinedCatalog.LoadAsync(sources, cancellationToken).ConfigureAwait(false);
        return Interlocked.CompareExchange(ref catalog, loaded, null) ?? loaded;
    }

    public int ActiveWorkers => merge.ActiveWorkers;

    // Origins are fixed by the published catalog, which lists one source per role in role order.
    private DemoSource? Owner(string providerId)
    {
        if (catalog is not { } published)
        {
            return null;
        }

        for (var i = 0; i < sources.Length; i++)
        {
            if (published.Sources[i].ProviderId == providerId)
            {
                return sources[i];
            }
        }

        return null;
    }

    /// <inheritdoc />
    /// <remarks>An unknown origin, or an operation that the named origin does not declare, reaches no source.</remarks>
    public Task<OperationResult> ExecuteAsync(
        OperationInvocation invocation, IProgress<RequestProgress> progress, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(invocation);
        ArgumentNullException.ThrowIfNull(progress);
        ObjectDisposedException.ThrowIf(state == State.Released, this);
        cancellationToken.ThrowIfCancellationRequested();
        var declared = catalog?.Operations?.Any(o => o.ProviderId == invocation.ProviderId &&
            o.Id == invocation.OperationId && o.Version == invocation.OperationVersion) == true;
        return declared && Owner(invocation.ProviderId)?.Operations is { } executor
            ? executor.ExecuteAsync(invocation, progress, cancellationToken)
            : Task.FromResult(OperationResult.Failure(ErrorCodes.UnknownOperation, "No source offers the operation."));
    }

    /// <inheritdoc />
    public long? ConfirmedGeneration(string providerId, string sourceSessionId) =>
        Owner(providerId)?.Sessions?.ConfirmedGeneration(providerId, sourceSessionId);

    /// <inheritdoc />
    public IReadOnlyList<SyntheticCounts> GetCounts()
    {
        if (catalog is not { } published)
        {
            return [];
        }

        return [.. sources.SelectMany((source, i) => (source.Diagnostics?.GetCounts() ?? [])
            .Where(c => c.ProviderId == published.Sources[i].ProviderId))];
    }

    public IAsyncEnumerable<IncomingReport> ReadAsync(CancellationToken cancellationToken) =>
        merge.ReadAsync(cancellationToken);

    public Task InitializeAsync(CancellationToken cancellationToken) =>
        SerializeAsync(InitializeCoreAsync, cancellationToken);

    private async Task InitializeCoreAsync(CancellationToken cancellationToken)
    {
        ObjectDisposedException.ThrowIf(state == State.Released, this);
        await LoadCatalogAsync(cancellationToken).ConfigureAwait(false);
        foreach (var source in sources)
        {
            await source.Lifecycle.InitializeAsync(cancellationToken).ConfigureAwait(false);
        }
    }

    public Task StartAsync(CancellationToken cancellationToken)
    {
        lock (startGate)
        {
            if (!starting.IsCompleted)
            {
                return starting.WaitAsync(cancellationToken);
            }

            starting = SerializeAsync(StartCoreAsync, cancellationToken);
            return starting;
        }
    }

    private async Task StartCoreAsync(CancellationToken cancellationToken)
    {
        ObjectDisposedException.ThrowIf(state == State.Released, this);
        cancellationToken.ThrowIfCancellationRequested();
        if (state == State.Stopping)
        {
            throw new InvalidOperationException("Complete shutdown before restarting.");
        }

        if (state == State.Started)
        {
            return;
        }

        var metadata = await LoadCatalogAsync(cancellationToken).ConfigureAwait(false);
        state = State.ReadyToStart;
        foreach (var source in sources)
        {
            await source.Lifecycle.StartAsync(cancellationToken).ConfigureAwait(false);
        }

        merge.Start(sources, metadata, OnStreamFault);
        state = State.Started;
    }

    public Task StopAsync(CancellationToken cancellationToken) =>
        SerializeAsync(StopCoreAsync, cancellationToken);

    private async Task StopCoreAsync(CancellationToken cancellationToken)
    {
        if (state is State.Released or State.Stopped)
        {
            return;
        }

        cancellationToken.ThrowIfCancellationRequested();
        state = State.Stopping;
        await ShutdownAsync(false, cancellationToken).ConfigureAwait(false);
        merge = new(capacity);
        state = State.Stopped;
    }

    public Task ReleaseAsync(CancellationToken cancellationToken) =>
        SerializeAsync(_ => ReleaseCoreAsync(cancellationToken), CancellationToken.None).WaitAsync(cancellationToken);

    private async Task ReleaseCoreAsync(CancellationToken cancellationToken)
    {
        if (state == State.Released)
        {
            return;
        }

        state = State.Released;
        await ShutdownAsync(true, cancellationToken).ConfigureAwait(false);
    }

    private async Task ShutdownAsync(bool release, CancellationToken token)
    {
        // An enumerator may need its owner to release resources before it can exit.
        var join = merge.DisposeAsync().AsTask();
        Array.Clear(faults);
        var children = sources.Select(async source =>
        {
            if (release)
            {
                source.Health.HealthChanged -= OnHealthChanged;
                await source.Lifecycle.ReleaseAsync(token).ConfigureAwait(false);
            }
            else
            {
                await source.Lifecycle.StopAsync(token).ConfigureAwait(false);
            }
        });
        var cleanup = Task.WhenAll(children.Append(join));
        try
        {
            await cleanup.WaitAsync(token).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
        }
        catch (OperationCanceledException)
        {
            // Observe any late failure even when the caller has exhausted its budget.
            _ = ObserveAsync(cleanup);
            throw;
        }
    }

    private static async Task ObserveAsync(Task task) =>
        await task.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);

    public ValueTask DisposeAsync() => new(ReleaseAsync(CancellationToken.None));
}
