using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Options;
using Moav.Client;
using Moav.Examples.Bff.Downstream;
using Moav.Examples.Bff.Records;

namespace Moav.Examples.Bff.Hosting;

/// <summary>
/// Owns the connection lifecycle of every client: connects without blocking start-up (local reads work while a gateway is
/// down), connects again after the SDK gave up, and releases subscriptions and clients on shutdown.
/// </summary>
internal sealed partial class GatewayConnector(IEnumerable<GatewayLink> links, IOptions<BffOptions> options, TimeProvider time, ILogger<GatewayConnector> logger) : BackgroundService
{
    protected override Task ExecuteAsync(CancellationToken stoppingToken) =>
        Task.WhenAll(links.Select(link => MaintainAsync(link, stoppingToken)));

    public override async Task StopAsync(CancellationToken cancellationToken)
    {
        await base.StopAsync(cancellationToken).ConfigureAwait(false);
        foreach (var link in links)
        {
            await link.Subscriptions.DisposeAsync().ConfigureAwait(false);
            await link.Client.DisposeAsync().ConfigureAwait(false);
        }
    }

    private async Task MaintainAsync(GatewayLink link, CancellationToken stoppingToken)
    {
        UpstreamState? reported = null;
        long? answering = null;
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                if (link.Client.Status == ConnectionStatus.Disconnected)
                {
                    await link.Client.ConnectAsync(stoppingToken).ConfigureAwait(false);
                }

                answering = await ReplaceStalledAsync(link, answering, stoppingToken).ConfigureAwait(false);
            }
            catch (MoavException error)
            {
                answering = null;
                var reason = error.GetType().Name;
                LogConnectFailed(logger, link.Name, reason);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                return;
            }

            var state = link.Status().State;
            if (state != reported)
            {
                reported = state;
                LogState(logger, link.Name, state);
            }

            await Task.Delay(options.Value.RetryDelayMs, stoppingToken).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        }
    }

    /// <summary>
    /// One reconnect attempt of the SDK can wait minutes for an answer that never comes, although the gateway is back.
    /// When the gateway has answered for <see cref="BffOptions.ReconnectStallMs"/> and the connection is still
    /// reconnecting, the connection is dropped so that the next round opens a new one; consumers then subscribe again.
    /// Returns when the gateway started answering during this reconnect, or null.
    /// </summary>
    private async Task<long?> ReplaceStalledAsync(GatewayLink link, long? answering, CancellationToken stoppingToken)
    {
        if (link.Client.Status != ConnectionStatus.Reconnecting)
        {
            return null;
        }

        // Throws while the gateway is down, which leaves the reconnect to the SDK and restarts the clock.
        await link.Client.GetSystemInfoAsync(stoppingToken).ConfigureAwait(false);
        var since = answering ?? time.GetTimestamp();
        if (time.GetElapsedTime(since).TotalMilliseconds < options.Value.ReconnectStallMs
            || link.Client.Status != ConnectionStatus.Reconnecting)
        {
            return since;
        }

        LogStalled(logger, link.Name);
        await link.Client.DisconnectAsync(stoppingToken).ConfigureAwait(false);
        return null;
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "Gateway {Gateway} answers but the connection did not recover; replacing it")]
    private static partial void LogStalled(ILogger logger, string gateway);

    [LoggerMessage(Level = LogLevel.Debug, Message = "Gateway {Gateway} is not reachable: {Error}")]
    private static partial void LogConnectFailed(ILogger logger, string gateway, string error);

    [LoggerMessage(Level = LogLevel.Information, Message = "Gateway {Gateway} is {State}")]
    private static partial void LogState(ILogger logger, string gateway, UpstreamState state);
}

/// <summary>Runs one <see cref="Collector"/> per gateway, whether or not anyone is connected downstream.</summary>
internal sealed partial class CollectorService(
    IEnumerable<GatewayLink> links,
    RecordStore store,
    CollectionState state,
    IOptions<BffOptions> options,
    TimeProvider time,
    ILogger<CollectorService> logger) : BackgroundService
{
    protected override Task ExecuteAsync(CancellationToken stoppingToken) =>
        Task.WhenAll(links.Select(link => CollectAsync(link, stoppingToken)));

    private async Task CollectAsync(GatewayLink link, CancellationToken stoppingToken)
    {
        var collector = new Collector(link.Name, link.Client, store, time);
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                if (link.IsConnected)
                {
                    await collector.RunOnceAsync(stoppingToken).ConfigureAwait(false);
                    state.SetUnavailable(link.Name, false);
                }
            }
            catch (MoavApiException error)
            {
                // The gateway answered and refused: typically history recording is disabled.
                state.SetUnavailable(link.Name, true);
                LogFailed(logger, link.Name, error.Code ?? error.GetType().Name);
            }
            catch (Exception error) when (error is MoavException or SqliteException)
            {
                LogFailed(logger, link.Name, error.GetType().Name);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                return;
            }

            await Task.Delay(options.Value.CollectIntervalMs, stoppingToken).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        }
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "Collection from {Gateway} failed: {Reason}")]
    private static partial void LogFailed(ILogger logger, string gateway, string reason);
}

/// <summary>The stored coverage, overridden while a gateway offers nothing to collect.</summary>
internal sealed class CollectionState(RecordStore store)
{
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, bool> unavailable = new(StringComparer.Ordinal);

    public void SetUnavailable(string gateway, bool value) => unavailable[gateway] = value;

    public CollectionDto Read(string gateway)
    {
        var collection = store.Collection(gateway);
        return unavailable.GetValueOrDefault(gateway) && collection.Coverage != CollectionCoverage.Incomplete
            ? collection with { Coverage = CollectionCoverage.Unavailable }
            : collection;
    }
}
