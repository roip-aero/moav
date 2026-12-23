using Moav.Provider.Abstractions;

namespace Moav.Provider.Demo;

public enum DemoRole { UavA, UavB, Station }

public sealed record DemoSource(DemoRole Role, IMetadataProvider Metadata, IReportSource Stream,
    IProviderLifecycle Lifecycle, IProviderHealth Health);

public sealed class DemoProvider : IMetadataProvider, IProviderLifecycle, IReportSource, IProviderHealth
{
    private readonly DemoSource[] sources;
    private readonly TimeProvider clock;
    private readonly SourceHealth?[] faults = new SourceHealth?[3];
    private readonly int capacity;
    private ProviderCatalog? catalog;
    private FairMerge merge;
    private enum State { ReadyToStart, Started, Stopped, Released }
    private State state;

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
        Volatile.Read(ref faults[i]) ?? s.Health.Current.Sources.Single())]);

    public bool IsDegraded => Current.Sources.Any(s => s.Connectivity != SourceConnectivity.Connected ||
        s.Activity is not (SourceActivity.Active or SourceActivity.Paused));

    private void OnHealthChanged(object? sender, ProviderHealthSnapshot snapshot) =>
        HealthChanged?.Invoke(this, Current);

    private void OnStreamFault(int index, string reason)
    {
        var origin = sources[index].Health.Current.Sources.Single().ProviderId;
        Volatile.Write(ref faults[index], new SourceHealth(origin, SourceConnectivity.Faulted,
            SourceActivity.Unavailable, reason, clock.GetUtcNow()));
        HealthChanged?.Invoke(this, Current);
    }

    public async ValueTask<ProviderCatalog> LoadCatalogAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return catalog ??= await CombinedCatalog.LoadAsync(sources, cancellationToken).ConfigureAwait(false);
    }

    public int ActiveWorkers => merge.ActiveWorkers;

    public IAsyncEnumerable<IncomingReport> ReadAsync(CancellationToken cancellationToken) =>
        merge.ReadAsync(cancellationToken);

    public async Task InitializeAsync(CancellationToken cancellationToken)
    {
        ObjectDisposedException.ThrowIf(state == State.Released, this);
        await LoadCatalogAsync(cancellationToken).ConfigureAwait(false);
        foreach (var source in sources)
        {
            await source.Lifecycle.InitializeAsync(cancellationToken).ConfigureAwait(false);
        }
    }

    public async Task StartAsync(CancellationToken cancellationToken)
    {
        ObjectDisposedException.ThrowIf(state == State.Released, this);
        cancellationToken.ThrowIfCancellationRequested();
        if (state == State.Started)
        {
            return;
        }

        await LoadCatalogAsync(cancellationToken).ConfigureAwait(false);
        state = State.ReadyToStart;
        foreach (var source in sources)
        {
            await source.Lifecycle.StartAsync(cancellationToken).ConfigureAwait(false);
        }

        merge.Start(sources, OnStreamFault);
        state = State.Started;
    }

    public async Task StopAsync(CancellationToken cancellationToken)
    {
        if (state is State.Released or State.Stopped)
        {
            return;
        }

        await merge.DisposeAsync().ConfigureAwait(false);
        Array.Clear(faults);
        merge = new(capacity);
        await Task.WhenAll(sources.Select(async s =>
            await s.Lifecycle.StopAsync(cancellationToken).ConfigureAwait(false))).ConfigureAwait(false);
        state = State.Stopped;
    }

    public async Task ReleaseAsync(CancellationToken cancellationToken)
    {
        if (state == State.Released)
        {
            return;
        }

        state = State.Released;
        try
        {
            await merge.DisposeAsync().ConfigureAwait(false);
        }
        finally
        {
            Array.Clear(faults);
            await Task.WhenAll(sources.Select(async s =>
            {
                try
                {
                    await s.Lifecycle.ReleaseAsync(cancellationToken).ConfigureAwait(false);
                }
                finally
                {
                    s.Health.HealthChanged -= OnHealthChanged;
                }
            })).ConfigureAwait(false);
        }

        cancellationToken.ThrowIfCancellationRequested();
    }

    public ValueTask DisposeAsync() => new(ReleaseAsync(CancellationToken.None));
}
