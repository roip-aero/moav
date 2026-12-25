using Microsoft.Extensions.Options;
using Moav.Application.Catalog;
using Moav.Application.Requests.Abstractions;
using Moav.Application.Requests.Admission;
using Moav.Application.Requests.Execution;
using Moav.Contracts.Requests;
using Moav.Gateway.Composition;
using Moav.Infrastructure.Sqlite.Requests;
using Moav.Provider.Abstractions;

namespace Moav.Gateway.Runtime;

/// <summary>
/// Dispatch and retention of durable requests. <see cref="ProviderHostedService"/> drives the order: reconcile
/// (<see cref="PrepareAsync"/>) before the provider starts, dispatch (<see cref="ActivateAsync"/>) after it started, and
/// <see cref="StopAsync"/> within the shutdown deadline.
/// </summary>
internal sealed partial class RequestRuntime(
    GatewayRuntime runtime,
    GatewayLedger ledger,
    RequestPublisher publisher,
    IOptions<RequestOptions> options,
    TimeProvider time,
    ILogger<RequestRuntime> logger) : IAdmissionEnvironment, IRequestDispatch, IDisposable
{
    /// <summary>Longest wait for handlers to exit; the rest of the shutdown deadline belongs to draining and release.</summary>
    internal static readonly TimeSpan DrainTimeout = TimeSpan.FromSeconds(10);

    private static readonly TimeSpan RetryDelay = TimeSpan.FromSeconds(1);
    private static readonly TimeSpan MaintenanceInterval = TimeSpan.FromMinutes(1);

    private static readonly TimeSpan FaultLogInterval = TimeSpan.FromSeconds(30);

    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, DateTimeOffset> reported = new(StringComparer.Ordinal);
    private readonly CancellationTokenSource stopping = new();
    private volatile RequestDispatcher? dispatcher;
    private volatile bool dispatching;
    private volatile bool closed;
    private volatile bool abandonedHandlers;
    private IOperationExecutor? executor;
    private Task activation = Task.CompletedTask;
    private Task maintenance = Task.CompletedTask;

    public string AdapterInstanceId => runtime.AdapterInstanceId ?? string.Empty;

    public CompiledCatalog? Catalog => runtime.Data?.Catalog;

    public bool Initialized => dispatching;

    public bool CanExecute(string providerId) => executor is not null && dispatching && !closed && runtime.AcceptsSubscriptions;

    public bool IsConnected(string providerId) => runtime.Provider?.Health is not { } health ||
        health.Current.Sources.Any(s => s.ProviderId == providerId &&
            s.Connectivity is SourceConnectivity.Connected or SourceConnectivity.Degraded);

    public void Signal() => dispatcher?.Signal();

    public Task<CancellationOutcome> CancelAsync(string requestId, CancellationToken cancellationToken) =>
        dispatcher?.CancelAsync(requestId, cancellationToken)
            ?? Task.FromException<CancellationOutcome>(new RequestLedgerUnavailableException("Requests are not ready."));

    /// <summary>Reconciles work left by an earlier run. An unavailable ledger is retried by activation.</summary>
    public async Task PrepareAsync(CompiledCatalog catalog, IOperationExecutor? operations, CancellationToken cancellationToken)
    {
        executor = operations;
        var created = new RequestDispatcher(ledger, catalog, operations, AdapterInstanceId, time, publisher,
            options.Value.Execution(), Fault);
        dispatcher = created;
        if (closed)
        {
            created.BeginShutdown();
            return;
        }

        var token = stopping.Token;
        maintenance = Task.Run(() => MaintainAsync(token), CancellationToken.None);
        try
        {
            await created.RecoverAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (Exception error) when (error is not (OperationCanceledException or OutOfMemoryException))
        {
            Fault(error);
        }
    }

    /// <summary>Starts dispatch, in the background while the ledger cannot be reconciled.</summary>
    public async Task ActivateAsync(CancellationToken cancellationToken)
    {
        if (!await TryStartAsync(cancellationToken).ConfigureAwait(false))
        {
            var token = stopping.Token;
            activation = Task.Run(() => RetryAsync(token), CancellationToken.None);
        }
    }

    public void BeginShutdown()
    {
        closed = true;
        dispatcher?.BeginShutdown();
    }

    /// <summary>Stops dispatch, waits for handlers and records what stays unresolved for the next start.</summary>
    public async Task StopAsync(CancellationToken cancellationToken)
    {
        BeginShutdown();
        await stopping.CancelAsync().ConfigureAwait(false);
        try
        {
            await Task.WhenAll(activation, maintenance).WaitAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
        }

        if (dispatcher is not { } running)
        {
            return;
        }

        using (var drain = new CancellationTokenSource(DrainTimeout, time))
        using (var bounded = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, drain.Token))
        {
            await running.StopAsync(bounded.Token).ConfigureAwait(false);
        }

        var active = running.ActiveExecutions;
        abandonedHandlers = active > 0;
        await running.DisposeAsync().ConfigureAwait(false);
        await ReportUnresolvedAsync(active).ConfigureAwait(false);
    }

    /// <summary>
    /// Waits for running ledger calls, so the gateway holds no handle on the file afterwards; call after
    /// <see cref="StopAsync"/>. Later calls are refused, except while an abandoned handler may still report late evidence.
    /// </summary>
    public Task ReleaseLedgerAsync(CancellationToken cancellationToken) =>
        ledger.DrainAsync(close: !abandonedHandlers, cancellationToken);

    public void Dispose() => stopping.Dispose();

    private async Task<bool> TryStartAsync(CancellationToken cancellationToken)
    {
        try
        {
            if (closed)
            {
                return true;
            }

            await dispatcher!.StartAsync(cancellationToken).ConfigureAwait(false);
            dispatching = true;
            return true;
        }
        catch (Exception error) when (error is not (OperationCanceledException or OutOfMemoryException))
        {
            Fault(error);
            return false;
        }
    }

    private async Task RetryAsync(CancellationToken token)
    {
        try
        {
            do
            {
                await Task.Delay(RetryDelay, time, token).ConfigureAwait(false);
            }
            while (!await TryStartAsync(token).ConfigureAwait(false));
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
        }
    }

    private async Task MaintainAsync(CancellationToken token)
    {
        var settings = options.Value;
        var retention = new RequestRetention(ledger, time, TimeSpan.FromHours(settings.RetentionHours));
        using var timer = new PeriodicTimer(MaintenanceInterval, time);
        try
        {
            while (await timer.WaitForNextTickAsync(token).ConfigureAwait(false))
            {
                try
                {
                    while (await retention.PurgeExpiredAsync(settings.MaintenanceBatchSize, token).ConfigureAwait(false) ==
                        settings.MaintenanceBatchSize)
                    {
                    }
                }
                catch (Exception error) when (error is not (OperationCanceledException or OutOfMemoryException))
                {
                    Fault(error);
                }
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
        }
    }

    private async Task ReportUnresolvedAsync(int activeHandlers)
    {
        try
        {
            int queued = 0, uncertain = 0;
            long after = 0;
            while (true)
            {
                var page = await ledger.ReadUnresolvedAsync(after, 200, CancellationToken.None).ConfigureAwait(false);
                if (page.IsEmpty)
                {
                    break;
                }

                queued += page.Count(r => r.Detail.Status == RequestStatus.Accepted);
                uncertain += page.Count(r => r.Detail.Status != RequestStatus.Accepted);
                after = page[^1].Sequence;
            }

            LogStopped(logger, queued, uncertain, activeHandlers);
        }
        catch (RequestLedgerUnavailableException error)
        {
            Fault(error);
        }
    }

    // Retried failures repeat every second; each failure type is logged at most once per interval.
    private void Fault(Exception error)
    {
        var type = error.GetType().Name;
        var now = time.GetUtcNow();
        if (!reported.TryGetValue(type, out var last) || now - last >= FaultLogInterval)
        {
            reported[type] = now;
            LogFault(logger, type);
        }
    }

    // Exception messages may quote provider data, so only the type is logged.
    [LoggerMessage(Level = LogLevel.Warning, Message = "Request processing failed ({Failure})")]
    private static partial void LogFault(ILogger logger, string failure);

    [LoggerMessage(Level = LogLevel.Information,
        Message = "Requests stopped with {Queued} queued and {Uncertain} unresolved; {Handlers} handlers still running")]
    private static partial void LogStopped(ILogger logger, int queued, int uncertain, int handlers);
}
