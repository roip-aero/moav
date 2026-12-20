using System.Globalization;
using System.Runtime.CompilerServices;
using Moav.Provider.Abstractions;

namespace Moav.Provider.SyntheticUavA;

/// <summary>
/// Deterministic synthetic source A. Publishes the embedded <c>a.overview</c> fixture catalog and, while started, produces one
/// schema-valid report per entity and period from seeded per-entity generators driven by the injected <see cref="TimeProvider"/>.
/// </summary>
/// <remarks>
/// <para>Lifecycle: <see cref="InitializeAsync"/> once, then any number of <see cref="StartAsync"/>/<see cref="StopAsync"/>
/// cycles, then <see cref="ReleaseAsync"/> (or <see cref="DisposeAsync"/>). Every start opens a new source session
/// <c>run-&lt;n&gt;</c> whose generators restart from the seed; observation IDs (<c>&lt;entityId&gt;-&lt;n&gt;</c>) are unique per
/// session. All operations are synchronous and complete immediately, so no graceful work can be cut short by cancellation.</para>
/// <para><see cref="ReadAsync"/> supports a single reader. It attaches to the running session (waiting for the next start if
/// none runs), yields its reports in production order and completes when that session stops (after draining reports already
/// buffered) or immediately when the provider is released.</para>
/// </remarks>
public sealed class SyntheticUavAProvider : IMetadataProvider, IReportSource, IProviderLifecycle, IProviderHealth
{
    private readonly TimeProvider time;
    private readonly int seed;
    private readonly TimeSpan period;
    private readonly int bufferCapacity;
    private readonly EmbeddedCatalog catalog;
    private readonly ProductionCounters counters = new();
    private readonly Lock gate = new();
    private State state = State.Created;
    private ProductionSession? session;
    private TaskCompletionSource<ProductionSession?> nextSession = NewSessionSignal();
    private int sessionCount;
    private int readerActive;
    private volatile ProviderHealthSnapshot current;

    /// <summary>Creates the provider. Both arguments are optional so it can be constructed without dependency injection.</summary>
    /// <param name="options">Settings, read once. Null uses defaults.</param>
    /// <param name="timeProvider">Clock and timers. Null uses <see cref="TimeProvider.System"/>.</param>
    /// <exception cref="ArgumentOutOfRangeException">An option is outside its accepted range.</exception>
    public SyntheticUavAProvider(SyntheticUavAOptions? options = null, TimeProvider? timeProvider = null)
    {
        options ??= new SyntheticUavAOptions();
        if (options.IntervalMs is { } intervalMs)
        {
            ArgumentOutOfRangeException.ThrowIfLessThan(intervalMs, 1, nameof(options));
            ArgumentOutOfRangeException.ThrowIfGreaterThan(intervalMs, SyntheticUavAOptions.MaxIntervalMs, nameof(options));
        }

        ArgumentOutOfRangeException.ThrowIfLessThan(options.BufferCapacity, 1, nameof(options));
        ArgumentOutOfRangeException.ThrowIfGreaterThan(options.BufferCapacity, SyntheticUavAOptions.MaxBufferCapacity, nameof(options));

        time = timeProvider ?? TimeProvider.System;
        catalog = EmbeddedCatalog.Instance;
        seed = options.Seed;
        bufferCapacity = options.BufferCapacity;
        period = TimeSpan.FromMilliseconds(options.IntervalMs ?? catalog.Report.ExpectedIntervalMs ?? 1000);
        current = Health(SourceConnectivity.Initializing, SourceActivity.Unavailable, reasonCode: null);
    }

    private enum State
    {
        Created,
        Initialized,
        Running,
        Stopped,
        Released,
    }

    /// <summary>Originating source providerId of this provider.</summary>
    public string ProviderId => catalog.Source.ProviderId;

    /// <summary>Production period: the option override or the report's catalog <c>expectedIntervalMs</c>.</summary>
    public TimeSpan Period => period;

    /// <summary>Source session ID of the running session, or null when not running.</summary>
    public string? CurrentSessionId
    {
        get
        {
            lock (gate)
            {
                return session?.Id;
            }
        }
    }

    /// <summary>Production counters across all sessions.</summary>
    public SyntheticUavAStatistics Statistics => counters.Snapshot();

    /// <inheritdoc />
    public ProviderHealthSnapshot Current => current;

    /// <inheritdoc />
    public event EventHandler<ProviderHealthSnapshot>? HealthChanged;

    /// <inheritdoc />
    public ValueTask<ProviderCatalog> LoadCatalogAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return ValueTask.FromResult(catalog.Catalog);
    }

    /// <inheritdoc />
    public Task InitializeAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        lock (gate)
        {
            ObjectDisposedException.ThrowIf(state == State.Released, this);
            if (state == State.Created)
            {
                state = State.Initialized;
                Transition(SourceConnectivity.Connected, SourceActivity.Unavailable, "initialized");
            }
        }

        return Task.CompletedTask;
    }

    /// <inheritdoc />
    /// <exception cref="InvalidOperationException">The provider has not been initialized.</exception>
    /// <exception cref="ObjectDisposedException">The provider has been released.</exception>
    public Task StartAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        lock (gate)
        {
            ObjectDisposedException.ThrowIf(state == State.Released, this);
            if (state == State.Created)
            {
                throw new InvalidOperationException("InitializeAsync must complete before StartAsync.");
            }

            if (state == State.Running)
            {
                return Task.CompletedTask;
            }

            var id = string.Create(CultureInfo.InvariantCulture, $"run-{++sessionCount}");
            var generators = catalog.Entities.Select(entity =>
                new EntityGenerator(seed, ProviderId, entity.Id, catalog.Report.Id, catalog.Report.SchemaVersion));
            var started = new ProductionSession(id, time, period, bufferCapacity, generators, counters, OnSessionFaulted);
            started.Start();
            session = started;
            state = State.Running;
            Transition(SourceConnectivity.Connected, SourceActivity.Active, "started");
            nextSession.TrySetResult(started);
        }

        return Task.CompletedTask;
    }

    /// <inheritdoc />
    public Task StopAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        lock (gate)
        {
            if (state != State.Running)
            {
                return Task.CompletedTask;
            }

            session?.Stop();
            session = null;
            nextSession = NewSessionSignal();
            state = State.Stopped;
            Transition(SourceConnectivity.Stopped, SourceActivity.Unavailable, "stopped");
        }

        return Task.CompletedTask;
    }

    /// <inheritdoc />
    /// <remarks>
    /// Release is entirely synchronous (cancel the timer, complete the buffer, wake the reader), so it always completes and
    /// never throws <see cref="OperationCanceledException"/>, even for an already cancelled token.
    /// </remarks>
    public Task ReleaseAsync(CancellationToken cancellationToken)
    {
        lock (gate)
        {
            if (state == State.Released)
            {
                return Task.CompletedTask;
            }

            var wasStopped = state == State.Stopped;
            state = State.Released;
            session?.Abandon();
            session = null;
            nextSession.TrySetResult(null);
            if (!wasStopped)
            {
                Transition(SourceConnectivity.Stopped, SourceActivity.Unavailable, "released");
            }
        }

        return Task.CompletedTask;
    }

    /// <summary>Idempotent fallback equivalent to <c>ReleaseAsync(CancellationToken.None)</c>.</summary>
    public ValueTask DisposeAsync() => new(ReleaseAsync(CancellationToken.None));

    /// <inheritdoc />
    /// <exception cref="InvalidOperationException">Another enumeration is already active (single reader).</exception>
    public async IAsyncEnumerable<IncomingReport> ReadAsync([EnumeratorCancellation] CancellationToken cancellationToken)
    {
        if (Interlocked.CompareExchange(ref readerActive, 1, 0) != 0)
        {
            throw new InvalidOperationException("The synthetic UAV A report source supports a single reader.");
        }

        try
        {
            var attached = await WaitForSessionAsync().WaitAsync(cancellationToken);
            if (attached is null)
            {
                yield break;
            }

            var reader = attached.Reports;
            while (await reader.WaitToReadAsync(cancellationToken))
            {
                while (!attached.Abandoned && reader.TryRead(out var report))
                {
                    yield return report;
                    cancellationToken.ThrowIfCancellationRequested();
                }

                if (attached.Abandoned)
                {
                    yield break;
                }
            }
        }
        finally
        {
            Volatile.Write(ref readerActive, 0);
        }
    }

    private static TaskCompletionSource<ProductionSession?> NewSessionSignal() =>
        new(TaskCreationOptions.RunContinuationsAsynchronously);

    private Task<ProductionSession?> WaitForSessionAsync()
    {
        lock (gate)
        {
            return state switch
            {
                State.Released => Task.FromResult<ProductionSession?>(null),
                State.Running => Task.FromResult(session),
                _ => nextSession.Task,
            };
        }
    }

    private void OnSessionFaulted(ProductionSession faulted)
    {
        lock (gate)
        {
            if (!ReferenceEquals(session, faulted))
            {
                return;
            }

            session = null;
            nextSession = NewSessionSignal();
            state = State.Stopped;
            Transition(SourceConnectivity.Faulted, SourceActivity.Unavailable, "generator-fault");
        }
    }

    // Called under the gate so transitions are published in order. Handlers must not block (IProviderHealth contract).
    private void Transition(SourceConnectivity connectivity, SourceActivity activity, string reasonCode)
    {
        var snapshot = Health(connectivity, activity, reasonCode);
        current = snapshot;
        HealthChanged?.Invoke(this, snapshot);
    }

    private ProviderHealthSnapshot Health(SourceConnectivity connectivity, SourceActivity activity, string? reasonCode) =>
        new([new SourceHealth(catalog.Source.ProviderId, connectivity, activity, reasonCode, time.GetUtcNow())]);
}
