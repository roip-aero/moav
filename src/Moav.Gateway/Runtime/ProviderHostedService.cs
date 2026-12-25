using System.Diagnostics.Metrics;
using Microsoft.Extensions.Options;
using Moav.Application;
using Moav.Application.Catalog;
using Moav.Application.Ingestion;
using Moav.Gateway.Composition;
using Moav.Gateway.Diagnostics;
using Moav.Gateway.Hubs;
using Moav.Provider.Abstractions;
using Moav.ServiceDefaults;

namespace Moav.Gateway.Runtime;

/// <summary>
/// Composes the configured provider and runs the ingestion path (operations.md "Configuration and startup").
/// </summary>
/// <remarks>
/// <para>Startup runs in the background so host startup never waits on a provider: initialize the provider, load and compile
/// its catalog (a <see cref="CatalogValidationException"/> is fatal: readiness reports "catalog invalid" and ingestion never
/// starts), create current state, the bounded channel and the ordered processor, start the processor and pump loops (the
/// pump's reader attaches to the provider before it starts), start the provider, then mark ready.</para>
/// <para>Durable requests are reconciled before dispatch starts, and dispatch starts once the provider has started.</para>
/// <para>Shutdown, within the host deadline: mark stopping (closing admission), stop dispatch, stop the provider, let the pump drain what the provider already
/// produced, complete the channel, let the processor drain it, release the provider and close every subscription.</para>
/// </remarks>
internal sealed partial class ProviderHostedService(
    GatewayRuntime runtime,
    HistoryRuntime history,
    RequestRuntime requests,
    SubscriptionDispatcher dispatcher,
    GatewayMetrics gatewayMetrics,
    IOptions<ProviderOptions> providerOptions,
    IProviderFactory providerFactory,
    IOptions<IngestionOptions> ingestionOptions,
    TimeProvider time,
    IMeterFactory meterFactory,
    IHostApplicationLifetime lifetime,
    ILogger<ProviderHostedService> logger,
    Func<ProviderCatalog, string, int, CompiledCatalog>? compileCatalog = null) : IHostedService, IDisposable
{
    /// <summary>Longest wait for the pump to drain a stopped provider before it is cancelled.</summary>
    internal static readonly TimeSpan PumpDrainTimeout = TimeSpan.FromSeconds(5);

    private readonly Func<ProviderCatalog, string, int, CompiledCatalog> compile = compileCatalog
        ?? ((catalog, adapter, depth) => CatalogCompiler.Compile(catalog, adapter, depth));

    private readonly CancellationTokenSource startupCts = new();
    private readonly CancellationTokenSource pumpCts = new();
    private readonly CancellationTokenSource processorCts = new();
    private Task startup = Task.CompletedTask;
    private Task pump = Task.CompletedTask;
    private Task processor = Task.CompletedTask;
    private ComposedProvider? provider;
    private IngestionChannel? channel;
    private IngestionMetrics? ingestionMetrics;
    private readonly Lock stopGate = new();
    private Task? stopTask;
    private CancellationTokenRegistration stoppingRegistration;
    private bool disposed;
    private volatile bool providerStarted;
    private volatile bool stopping;

    public Task StartAsync(CancellationToken cancellationToken)
    {
        // Hub connections and delivery loops are closed as soon as stopping begins, before the server waits for them.
        stoppingRegistration = lifetime.ApplicationStopping.Register(() =>
        {
            requests.BeginShutdown();
            dispatcher.BeginShutdown();
        });
        if (!runtime.IsConfigured)
        {
            LogNoProvider(logger);
            return Task.CompletedTask;
        }

        // Never block host startup on the provider; readiness reports progress instead.
        startup = Task.Run(() => StartCoreAsync(startupCts.Token), CancellationToken.None);
        return Task.CompletedTask;
    }

    /// <summary>
    /// Stops ingestion once. Idempotent: a host that stops twice (for example <c>WebApplicationFactory</c> with Kestrel)
    /// waits for the first stop, bounded by its own token, and a stop after <see cref="Dispose"/> does nothing.
    /// </summary>
    public async Task StopAsync(CancellationToken cancellationToken)
    {
        Task task;
        bool first;
        lock (stopGate)
        {
            first = stopTask is null;
            stopTask ??= disposed ? Task.CompletedTask : StopCoreAsync(cancellationToken);
            task = stopTask;
        }

        if (first)
        {
            await task.ConfigureAwait(false);
        }
        else
        {
            await WaitBoundedAsync(task, cancellationToken).ConfigureAwait(false);
        }
    }

    public void Dispose()
    {
        lock (stopGate)
        {
            if (disposed)
            {
                return;
            }

            disposed = true;

            // A stop still in flight keeps using its token sources; it is the host's last call, so they are left to the GC.
            if (stopTask is { IsCompleted: false })
            {
                return;
            }
        }

        stoppingRegistration.Dispose();
        startupCts.Dispose();
        pumpCts.Dispose();
        processorCts.Dispose();
    }

    private async Task StopCoreAsync(CancellationToken hostToken)
    {
        using var deadline = new CancellationTokenSource(ServiceDefaultsExtensions.DefaultShutdownTimeout, time);
        using var shutdown = CancellationTokenSource.CreateLinkedTokenSource(hostToken, deadline.Token);
        var cancellationToken = shutdown.Token;
        if (!runtime.IsConfigured)
        {
            await dispatcher.CloseAllAsync(cancellationToken).ConfigureAwait(false);
            return;
        }

        stopping = true;
        requests.BeginShutdown();
        runtime.MarkStopping();
        await startupCts.CancelAsync().ConfigureAwait(false);
        await WaitBoundedAsync(startup, cancellationToken).ConfigureAwait(false);

        // Dispatch stops now, while the provider drains. It is joined before the provider is released.
        var requestStop = Task.Run(() => requests.StopAsync(cancellationToken), CancellationToken.None);

        var released = false;
        if (provider is { } composed)
        {
            // Isolate even the synchronous part of provider calls. A provider may ignore cancellation.
            var stop = Task.Run(() => StopProviderAsync(composed, cancellationToken), CancellationToken.None);
            await WaitBoundedAsync(stop, cancellationToken).ConfigureAwait(false);

            // The pump completes once the provider's stopped session has been drained. A provider that never started
            // never ends its stream, so cancel the pump instead of waiting for it; a pump that does not finish draining
            // within PumpDrainTimeout is cancelled too, so shutdown never waits for the host deadline.
            if (!providerStarted || !await WaitBoundedAsync(pump, PumpDrainTimeout, cancellationToken).ConfigureAwait(false))
            {
                await pumpCts.CancelAsync().ConfigureAwait(false);
                await WaitBoundedAsync(pump, cancellationToken).ConfigureAwait(false);
            }

            channel?.Writer.TryComplete();
            if (!await WaitBoundedAsync(processor, cancellationToken).ConfigureAwait(false))
            {
                LogDrainIncomplete(logger, channel?.Depth ?? 0);
                await processorCts.CancelAsync().ConfigureAwait(false);
            }

            await history.StopAsync(cancellationToken).ConfigureAwait(false);
            await WaitBoundedAsync(requestStop, cancellationToken).ConfigureAwait(false);

            // Preserve stop-before-release even when the host has stopped waiting.
            var release = Task.Run(async () =>
            {
                await stop.ConfigureAwait(false);
                return await ReleaseProviderAsync(composed, cancellationToken).ConfigureAwait(false);
            }, CancellationToken.None);
            released = await WaitBoundedAsync(release, cancellationToken).ConfigureAwait(false)
                && await release.ConfigureAwait(false);
            if (!released && cancellationToken.IsCancellationRequested)
            {
                LogReleaseIncomplete(logger, channel?.Depth ?? 0);
            }
        }

        await WaitBoundedAsync(requestStop, cancellationToken).ConfigureAwait(false);
        await dispatcher.CloseAllAsync(cancellationToken).ConfigureAwait(false);

        // Last use of the ledger: once the host has stopped, no call holds requests.db open.
        await WaitBoundedAsync(requests.ReleaseLedgerAsync(CancellationToken.None), cancellationToken).ConfigureAwait(false);
        ingestionMetrics?.Dispose();
        if (provider?.Health is { } health)
        {
            health.HealthChanged -= runtime.NotifyHealthChanged;
        }

        runtime.MarkStopped(released);
        LogStopped(logger, runtime.Data?.Processor.Counters.Accepted ?? 0);
    }

    private static async Task<bool> WaitBoundedAsync(Task task, TimeSpan timeout, CancellationToken cancellationToken)
    {
        using var bounded = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        bounded.CancelAfter(timeout);
        return await WaitBoundedAsync(task, bounded.Token).ConfigureAwait(false);
    }

    private static async Task<bool> WaitBoundedAsync(Task task, CancellationToken cancellationToken)
    {
        try
        {
            await task.WaitAsync(cancellationToken).ConfigureAwait(false);
            return true;
        }
        catch (OperationCanceledException)
        {
            return task.IsCompleted;
        }
    }

    private async Task StartCoreAsync(CancellationToken cancellationToken)
    {
        try
        {
            var ingestion = ingestionOptions.Value;
            var composed = providerFactory.Create(providerOptions.Value, time)
                ?? throw new InvalidOperationException("No provider is configured.");
            provider = composed;
            runtime.Provider = composed;
            if (composed.Health is { } health)
            {
                health.HealthChanged += runtime.NotifyHealthChanged;
            }

            await composed.Lifecycle.InitializeAsync(cancellationToken).ConfigureAwait(false);
            var providerCatalog = await composed.Metadata.LoadCatalogAsync(cancellationToken).ConfigureAwait(false);

            // Schema compilation is synchronous and cannot be cancelled. Only the immutable
            // catalog and compiler inputs may outlive shutdown, never the startup sequence.
            var compiler = compile;
            var adapter = runtime.AdapterInstanceId!;
            var depth = ingestion.MaxDepth;
            var compilation = Task.Run(() => compiler(providerCatalog, adapter, depth), cancellationToken);
            CompiledCatalog catalog;
            try
            {
                catalog = await compilation.WaitAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                // Observe a late failure without touching disposed host services.
                _ = compilation.ContinueWith(static task => _ = task.Exception, CancellationToken.None,
                    TaskContinuationOptions.OnlyOnFaulted, TaskScheduler.Default);
                throw;
            }
            catch (CatalogValidationException ex)
            {
                foreach (var error in ex.Errors)
                {
                    LogCatalogError(logger, error);
                }

                runtime.MarkCatalogInvalid();
                return;
            }

            cancellationToken.ThrowIfCancellationRequested();
            var live = await history.StartAsync(catalog, ingestion, cancellationToken).ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
            // Work left by an earlier run is reconciled before anything can be dispatched.
            await requests.PrepareAsync(catalog, composed.Operations, cancellationToken).ConfigureAwait(false);
            var ingestionChannel = new IngestionChannel(ingestion);
            channel = ingestionChannel;
            ingestionMetrics = new IngestionMetrics(meterFactory, () => ingestionChannel.Depth);
            var ordered = new IngestionProcessor(
                catalog,
                live,
                time,
                ingestion,
                new IngestionDiagnostics(ingestion.DiagnosticCapacity),
                runtime.GatewaySessionId,
                ingestionMetrics, recorder: history.Recorder,
                rejectionWarning: code => LogRejected(logger, code));
            runtime.Publish(new RuntimeData(catalog, live, ordered));

            // Both loops are invoked directly so their synchronous parts run now: the pump's reader is attached to the
            // provider's report source before the provider starts, so a stop can always end the pump's stream.
            processor = RunLoopAsync("processor", history.ProcessAsync(ordered, ingestionChannel, processorCts.Token));
            pump = RunLoopAsync("pump", ReportPump.RunAsync(composed.Reports, ingestionChannel.Writer, time, pumpCts.Token, composed.Sessions is { } sessions ? sessions.ConfirmedGeneration : null, history.Recorder));

            await composed.Lifecycle.StartAsync(cancellationToken).ConfigureAwait(false);
            providerStarted = true;
            await requests.ActivateAsync(cancellationToken).ConfigureAwait(false);
            runtime.MarkReady($"catalog {catalog.Revision} validated; provider started");
            if (composed.Health is { } running)
            {
                gatewayMetrics.ObserveSources(running.Current);
            }

            LogReady(logger, runtime.AdapterInstanceId!, catalog.Revision, runtime.GatewaySessionId);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // Shutdown began during startup.
        }
        catch (Exception ex)
        {
            var failure = ex.GetType().Name;
            LogStartupFailed(logger, failure);
            runtime.MarkFaulted("provider startup failed");
        }
    }

    private async Task RunLoopAsync(string name, Task loop)
    {
        try
        {
            await loop.ConfigureAwait(false);
            if (!stopping)
            {
                LogLoopEnded(logger, name);
                runtime.MarkFaulted($"ingestion {name} ended unexpectedly");
            }
        }
        catch (OperationCanceledException) when (stopping)
        {
            // Cancelled by shutdown.
        }
        catch (Exception ex)
        {
            LogLoopFailed(logger, name, ex.GetType().Name);
            runtime.MarkFaulted($"ingestion {name} failed");

            // A failed processor can no longer drain the channel; stop the pump rather than block it forever.
            await pumpCts.CancelAsync().ConfigureAwait(false);
        }
    }

    private async Task StopProviderAsync(ComposedProvider composed, CancellationToken cancellationToken)
    {
        try
        {
            await composed.Lifecycle.StopAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            LogProviderStopFailed(logger, ex.GetType().Name);
        }
    }

    private async Task<bool> ReleaseProviderAsync(ComposedProvider composed, CancellationToken cancellationToken)
    {
        try
        {
            await composed.Lifecycle.ReleaseAsync(cancellationToken).ConfigureAwait(false);
            return true;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            LogProviderReleaseFailed(logger, ex.GetType().Name);
            try
            {
                await composed.Lifecycle.DisposeAsync().ConfigureAwait(false);
            }
            catch (Exception failure) when (failure is not OutOfMemoryException)
            {
                LogProviderReleaseFailed(logger, failure.GetType().Name);
            }

            return false;
        }
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "Report rejected ({Code}). Further rejection warnings suppressed for one minute")]
    private static partial void LogRejected(ILogger logger, string code);

    [LoggerMessage(Level = LogLevel.Information, Message = "No provider configured; serving host probes only")]
    private static partial void LogNoProvider(ILogger logger);

    [LoggerMessage(Level = LogLevel.Information, Message = "Provider {AdapterInstanceId} ready with catalog {CatalogRevision}; gateway session {GatewaySessionId}")]
    private static partial void LogReady(ILogger logger, string adapterInstanceId, string catalogRevision, string gatewaySessionId);

    [LoggerMessage(Level = LogLevel.Critical, Message = "Catalog validation error: {Error}")]
    private static partial void LogCatalogError(ILogger logger, string error);

    // Exception messages may quote provider data, so only the type is logged.
    [LoggerMessage(Level = LogLevel.Critical, Message = "Provider startup failed ({Failure})")]
    private static partial void LogStartupFailed(ILogger logger, string failure);

    [LoggerMessage(Level = LogLevel.Error, Message = "Ingestion {Loop} ended unexpectedly")]
    private static partial void LogLoopEnded(ILogger logger, string loop);

    [LoggerMessage(Level = LogLevel.Error, Message = "Ingestion {Loop} failed ({Failure})")]
    private static partial void LogLoopFailed(ILogger logger, string loop, string failure);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Provider stop failed ({Failure})")]
    private static partial void LogProviderStopFailed(ILogger logger, string failure);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Provider release failed ({Failure})")]
    private static partial void LogProviderReleaseFailed(ILogger logger, string failure);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Shutdown deadline reached before provider release with {Remaining} reports queued")]
    private static partial void LogReleaseIncomplete(ILogger logger, int remaining);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Shutdown deadline reached with {Remaining} reports still queued")]
    private static partial void LogDrainIncomplete(ILogger logger, int remaining);

    [LoggerMessage(Level = LogLevel.Information, Message = "Ingestion stopped after {Accepted} accepted reports")]
    private static partial void LogStopped(ILogger logger, long accepted);
}
