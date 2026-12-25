using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using Moav.Client;
using Moav.Contracts.Catalog;
using Moav.Contracts.History;
using Moav.Contracts.Identity;
using Moav.Contracts.Subscriptions;

namespace Moav.Load;

internal sealed record OverloadResult(int GatewayCores, int StalledStreams, int QueryWorkers, int QueriesSucceeded,
    int QueriesRefused, int QueriesFailed, long StalledDisclosedLost, long StalledDroppedBatches, string StalledStatus);

/// <summary>
/// Deliberate overload: the gateway is confined to one logical processor while a consumer stops reading its socket and more
/// history queries run than the gateway admits (16).
/// </summary>
internal static class Overload
{
    private const int Clients = 8;
    private const int QueriesPerClient = 4;
    private static readonly string[] DegradationCounters =
    [
        "moav.ingestion.queue.producer_waits", "moav.ingestion.lost", "moav.gateway.delivery.lost",
        "moav.gateway.delivery.slow_consumers", "moav.subscription.queue.overflow",
    ];

    public static async Task<OverloadResult> RunAsync(GatewayProcess gateway, IReadOnlyList<SignalDescriptor> signals, string entity,
        TimeSpan duration, CancellationToken token)
    {
        using var relay = new Relay(gateway.Address);
        await using var stalled = new CommunicationClient(new CommunicationClientOptions { BaseAddress = relay.Address });
        await stalled.ConnectAsync(token);
        var keys = signals.Take(Consumers.BackendStreams).Select(s => new StreamKey(s.ProviderId, entity, s.Id)).ToList();
        var subscription = await stalled.SubscribeSignalsAsync(keys,
            new SignalSubscriptionOptions { Delivery = DeliveryMode.EveryObservation }, token);
        using var readerStop = CancellationTokenSource.CreateLinkedTokenSource(token);
        var reader = Task.Run(async () =>
        {
            try
            {
                await foreach (var batch in subscription.ReadAllAsync(readerStop.Token))
                {
                    _ = batch;
                }
            }
            catch (Exception error) when (error is OperationCanceledException or MoavException)
            {
            }
        }, CancellationToken.None);

        var queryClients = Enumerable.Range(0, Clients)
            .Select(_ => new CommunicationClient(new CommunicationClientOptions { BaseAddress = gateway.Address, MaxRetryAttempts = 1 }))
            .ToList();
        int succeeded = 0, refused = 0, failed = 0;
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(token);
        relay.Stall(true);
        gateway.Limit(1);
        var before = gateway.Latest;
        var streams = signals.Take(Queries.CurrentStreams).Select(s => new SignalKey(s.ProviderId, entity, s.Id)).ToList();
        var queries = queryClients.SelectMany(client => Enumerable.Range(0, QueriesPerClient).Select(_ => Task.Run(async () =>
        {
            while (!stop.IsCancellationRequested)
            {
                try
                {
                    var now = DateTimeOffset.UtcNow;
                    await client.QuerySignalHistoryAsync(new HistoryQuery<SignalKey>(streams, now.AddMinutes(-1).UtcDateTime.ToString("O"),
                        now.UtcDateTime.ToString("O"), TimeBasis.Received), stop.Token);
                    Interlocked.Increment(ref succeeded);
                }
                catch (MoavApiException error) when ((int)error.Status is 429 or 503)
                {
                    Interlocked.Increment(ref refused);
                    await Task.Delay(50, CancellationToken.None);
                }
                catch (MoavException)
                {
                    Interlocked.Increment(ref failed);
                }
                catch (OperationCanceledException)
                {
                }
            }
        }, CancellationToken.None))).ToList();
        // Socket buffers take a variable time to fill: hold the overload until the gateway shows it, up to a fixed bound.
        var held = Stopwatch.StartNew();
        while (held.Elapsed < duration || (held.Elapsed < duration * 5 && refused == 0 && !Degraded(before, gateway.Latest)))
        {
            await Task.Delay(TimeSpan.FromMilliseconds(250), token);
        }

        await stop.CancelAsync();
        await Task.WhenAll(queries);

        gateway.Limit(GatewayProcess.Cores);
        relay.Stall(false);
        // Give a gap that was waiting on the stalled socket the chance to arrive.
        await Task.WhenAny(subscription.Completion, Task.Delay(TimeSpan.FromSeconds(3), token));
        var result = new OverloadResult(1, keys.Count, Clients * QueriesPerClient, succeeded, refused, failed,
            subscription.LostObservations, subscription.DroppedBatches, subscription.Status.ToString());
        await readerStop.CancelAsync();
        await reader;
        foreach (var client in queryClients)
        {
            await client.DisposeAsync();
        }

        return result;
    }

    private static bool Degraded(Sample before, Sample now) =>
        now.Delayed > before.Delayed || DegradationCounters.Any(name => now.Counter(name) > before.Counter(name));

    /// <summary>A loopback TCP forwarder that can stop draining the server side, as a consumer that stopped reading does.</summary>
    private sealed class Relay : IDisposable
    {
        private readonly TcpListener listener = new(IPAddress.Loopback, 0);
        private readonly CancellationTokenSource stopping = new();
        private readonly Uri target;
        private volatile bool stalled;

        public Relay(Uri target)
        {
            this.target = target;
            listener.Start();
            Address = new Uri($"http://127.0.0.1:{((IPEndPoint)listener.LocalEndpoint).Port}/");
            _ = AcceptAsync();
        }

        public Uri Address { get; }

        public void Stall(bool value) => stalled = value;

        public void Dispose()
        {
            stopping.Cancel();
            listener.Stop();
        }

        private async Task AcceptAsync()
        {
            try
            {
                while (true)
                {
                    var client = await listener.AcceptTcpClientAsync(stopping.Token);
                    _ = ForwardAsync(client);
                }
            }
            catch (Exception error) when (error is OperationCanceledException or SocketException)
            {
            }
        }

        private async Task ForwardAsync(TcpClient client)
        {
            using (client)
            {
                using var server = new TcpClient();
                try
                {
                    await server.ConnectAsync(target.Host, target.Port, stopping.Token);
                    await Task.WhenAny(
                        PumpAsync(client.GetStream(), server.GetStream(), false),
                        PumpAsync(server.GetStream(), client.GetStream(), true));
                }
                catch (Exception error) when (error is OperationCanceledException or IOException or SocketException)
                {
                }
            }
        }

        private async Task PumpAsync(NetworkStream from, NetworkStream to, bool stallable)
        {
            var buffer = new byte[16 * 1024];
            try
            {
                while (true)
                {
                    while (stallable && stalled)
                    {
                        await Task.Delay(50, stopping.Token);
                    }

                    var read = await from.ReadAsync(buffer, stopping.Token);
                    if (read == 0)
                    {
                        return;
                    }

                    await to.WriteAsync(buffer.AsMemory(0, read), stopping.Token);
                }
            }
            catch (Exception error) when (error is OperationCanceledException or IOException or ObjectDisposedException)
            {
            }
        }
    }
}
