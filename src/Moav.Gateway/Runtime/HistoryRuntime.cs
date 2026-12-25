using Microsoft.Extensions.Options;
using Moav.Application;
using Moav.Application.Catalog;
using Moav.Application.History.Contracts;
using Moav.Application.History.Maintenance;
using Moav.Application.History.Models;
using Moav.Application.History.Recording;
using Moav.Application.History.Restoration;
using Moav.Application.Ingestion;
using Moav.Application.Live;
using Moav.Gateway.Composition;

namespace Moav.Gateway.Runtime;

/// <summary>Starts only after catalog compilation. Provider shutdown owns the drain boundary.</summary>
internal sealed partial class HistoryRuntime(IServiceProvider services, IOptions<HistoryOptions> settings,
    TimeProvider time, GatewayRuntime runtime, ILogger<HistoryRuntime> logger) : IDisposable
{
    private readonly CancellationTokenSource stopping = new();
    private readonly SemaphoreSlim checkpoints = new(1, 1);
    private Task maintenance = Task.CompletedTask;
    private IHistoryStore? store;
    private volatile bool failed;
    public HistoryRecorder? Recorder { get; private set; }
    public bool Initialized => !settings.Value.Enabled || Recorder is not null;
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
            LogFailure(logger, ex.GetType().Name, "initialization");
        }
        return restored ?? new LiveState(catalog, time, ingestion);
    }

    // Live.Commit precedes Offer. Only the current admission can be in that
    // window. Check its actual published reference, including duplicate arrivals.
    private sealed record Publication(AdmittedReport Admission, long PreviousSequence);
    private volatile Publication? publishing;

    public bool IsPending(string reference)
    {
        if (publishing is { } current && runtime.Data is { } data)
        {
            var report = current.Admission.Report;
            var arrival = data.Live.QueryReportArrival(report.ProviderId, report.EntityId, report.ReportId);
            if (arrival?.ObservationRef == reference && arrival.IngestionSequence > current.PreviousSequence)
            {
                return true;
            }
        }
        return Recorder!.IsPending(reference);
    }

    public async Task ProcessAsync(IngestionProcessor processor, IngestionChannel channel, CancellationToken token)
    {
        if (Recorder is not { } recorder)
        {
            await processor.RunAsync(channel.Reader, token).ConfigureAwait(false);
            return;
        }

        var live = runtime.Data!.Live;
        await foreach (var admission in channel.Reader.ReadAllAsync(token).ConfigureAwait(false))
        {
            publishing = new(admission, live.CommittedSequence);
            try
            {
                processor.Process(admission);
                recorder.AdmissionProcessed(admission.ReceivedAt);
            }
            finally
            {
                publishing = null;
            }
        }
    }

    private Task MarkAsync(RecorderEvent kind, CancellationToken token) =>
        store!.RecordLifecycleAsync(new(runtime.GatewaySessionId, kind, time.GetUtcNow()), token);

    // Serialize sampling and persistence so concurrent requests cannot publish older evidence last.
    public async Task CheckpointAsync(CancellationToken token)
    {
        await checkpoints.WaitAsync(token).ConfigureAwait(false);
        try
        {
            if (!stopping.IsCancellationRequested)
            {
                await Recorder!.CheckpointAsync(runtime.GatewaySessionId, RecorderEvent.Checkpoint, token).ConfigureAwait(false);
            }
        }
        finally
        {
            checkpoints.Release();
        }
    }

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
                    await CheckpointAsync(token).ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is not (OperationCanceledException or OutOfMemoryException))
                {
                    failed = true;
                    LogFailure(logger, ex.GetType().Name, "maintenance");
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
                await Task.Run(() => recorder.CheckpointAsync(runtime.GatewaySessionId, RecorderEvent.Stopped, token), token).WaitAsync(token).ConfigureAwait(false);
            }
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            failed = true;
            LogFailure(logger, ex.GetType().Name, "shutdown");
        }
        finally
        {
            var status = recorder.Status;
            LogStopped(logger, status.Committed, status.Lost, status.Unresolved);
            await recorder.DisposeAsync().ConfigureAwait(false);
        }
    }

    public void Dispose()
    {
        checkpoints.Dispose();
        stopping.Dispose();
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "History degraded: {Stage} failed ({Failure})")]
    private static partial void LogFailure(ILogger logger, string failure, string stage);

    [LoggerMessage(Level = LogLevel.Information, Message = "Recording stopped with {Committed} committed, {Lost} lost and {Unresolved} unresolved")]
    private static partial void LogStopped(ILogger logger, long committed, long lost, long unresolved);
}
