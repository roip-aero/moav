using Microsoft.Extensions.Options;
using Moav.Application;
using Moav.Application.Catalog;
using Moav.Application.History.Contracts;
using Moav.Application.History.Maintenance;
using Moav.Application.History.Models;
using Moav.Application.History.Recording;
using Moav.Application.History.Restoration;
using Moav.Application.Live;
using Moav.Gateway.Composition;

namespace Moav.Gateway.Runtime;

/// <summary>Starts only after catalog compilation. Provider shutdown owns the drain boundary.</summary>
internal sealed partial class HistoryRuntime(IServiceProvider services, IOptions<HistoryOptions> settings,
    TimeProvider time, GatewayRuntime runtime, ILogger<HistoryRuntime> logger) : IDisposable
{
    private readonly CancellationTokenSource stopping = new();
    private Task maintenance = Task.CompletedTask;
    private IHistoryStore? store;
    private volatile bool failed;
    public HistoryRecorder? Recorder { get; private set; }
    public bool Degraded => failed || Recorder?.Status is { Failures: > 0 } or { Lost: > 0 } or { Uncertain: true };

    public async Task<LiveState> StartAsync(CompiledCatalog catalog, IngestionOptions ingestion, CancellationToken token)
    {
        var options = settings.Value;
        LiveState? restored = null;
        if (!options.Enabled)
        {
            return new LiveState(catalog, time, ingestion);
        }
        try
        {
            store = services.GetRequiredService<IHistoryStore>();
            restored = await CurrentStateRestoration.RestoreAsync(store, catalog, time, ingestion,
                runtime.GatewaySessionId, token).ConfigureAwait(false);
            await store.SaveCatalogAsync(catalog.Manifest, token).ConfigureAwait(false);
            await MarkAsync(RecorderEvent.Started, token).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            var worker = services.GetRequiredService<HistoryMaintenance>();
            Recorder = services.GetRequiredService<Func<HistoryRecorder>>()();
            var stopToken = stopping.Token;
            maintenance = Task.Run(() => MaintainAsync(worker, stopToken), CancellationToken.None);
        }
        catch (Exception ex) when (ex is not (OperationCanceledException or OutOfMemoryException))
        {
            failed = true;
            LogFailure(logger, ex);
        }
        return restored ?? new LiveState(catalog, time, ingestion);
    }

    private Task MarkAsync(RecorderEvent kind, CancellationToken token) =>
        store!.RecordLifecycleAsync(new(runtime.GatewaySessionId, kind, time.GetUtcNow()), token);

    private async Task MaintainAsync(HistoryMaintenance worker, CancellationToken token)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromMinutes(1), time);
        try
        {
            while (await timer.WaitForNextTickAsync(token).ConfigureAwait(false))
            {
                try
                {
                    await worker.CheckAsync(token).ConfigureAwait(false);
                    if (Recorder?.Status is { Depth: 0, InFlight: 0, Uncertain: false, Lost: 0 })
                    {
                        await MarkAsync(RecorderEvent.Checkpoint, token).ConfigureAwait(false);
                    }
                }
                catch (Exception ex) when (ex is not (OperationCanceledException or OutOfMemoryException))
                {
                    failed = true;
                    LogFailure(logger, ex);
                }
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
        }
    }

    public async Task StopAsync(CancellationToken token)
    {
        await stopping.CancelAsync().ConfigureAwait(false);
        if (Recorder is not { } recorder)
        {
            return;
        }
        try
        {
            await recorder.CompleteAsync(token).ConfigureAwait(false);
            await maintenance.WaitAsync(token).ConfigureAwait(false);
            if (!recorder.Status.Uncertain)
            {
                await Task.Run(() => MarkAsync(RecorderEvent.Stopped, token), token).WaitAsync(token).ConfigureAwait(false);
            }
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            failed = true;
            LogFailure(logger, ex);
        }
        finally
        {
            var status = recorder.Status;
            LogStopped(logger, status.Committed, status.Lost, status.Unresolved);
            await recorder.DisposeAsync().ConfigureAwait(false);
        }
    }

    public void Dispose() => stopping.Dispose();

    [LoggerMessage(Level = LogLevel.Warning, Message = "History degraded")]
    private static partial void LogFailure(ILogger logger, Exception exception);

    [LoggerMessage(Level = LogLevel.Information, Message = "Recording stopped with {Committed} committed, {Lost} lost and {Unresolved} unresolved")]
    private static partial void LogStopped(ILogger logger, long committed, long lost, long unresolved);
}
