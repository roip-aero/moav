using System.Text.Json;
using Moav.Contracts.History;
using Moav.Contracts.Identity;
using Moav.Contracts.Serialization;
using Moav.Contracts.Subscriptions;

namespace Moav.Client.Tests;

/// <summary>Reconnect backfill against the real gateway and SQLite recorder, between maintenance ticks.</summary>
public sealed class RecorderBackfillTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Theory]
    [InlineData(0)]
    [InlineData(1500)]
    public async Task ReconnectBackfillCompletes(int clientAheadMs)
    {
        var directory = Directory.CreateTempSubdirectory();
        try
        {
            await using var gateway = new KestrelGateway { HistoryPath = Path.Combine(directory.FullName, "history.sqlite") };
            await gateway.InitializeAsync();
            using var handler = new CoverageProbe();
            using var http = new HttpClient(handler);
            await using var client = new CommunicationClient(
                gateway.Options(o => o.TimeProvider = new SkewedTime(TimeSpan.FromMilliseconds(clientAheadMs))), http);
            await client.ConnectAsync(Ct);
            var handle = await client.SubscribeSignalsAsync([new StreamKey("demo.uav-a", "unit-a", "a.level")], new SignalSubscriptionOptions
            {
                Delivery = DeliveryMode.EveryObservation,
                Recovery = new(RecoveryMode.HistoricalBackfill, TimeSpan.FromMinutes(1))
            }, Ct);
            await handle.ReadAllAsync(Ct).FirstAsync(Ct);

            gateway.AbortHubConnections();
            await Eventually.TrueAsync(() => handle.LastRecovery != null, "recovery result");

            Assert.True(handle.LastRecovery!.Complete, handle.LastRecovery.Reason);
            // The first status belongs to the baseline captured at subscription.
            var statuses = handler.Statuses.ToArray()[1..];
            Assert.Equal(Continuity.Complete, statuses[^1]);
            if (clientAheadMs > 0)
            {
                Assert.Equal(Continuity.Unknown, statuses[0]);
            }
        }
        finally
        {
            directory.Delete(true);
        }
    }

    private sealed class SkewedTime(TimeSpan ahead) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => System.GetUtcNow() + ahead;
    }

    private sealed class CoverageProbe() : DelegatingHandler(new SocketsHttpHandler())
    {
        public System.Collections.Concurrent.ConcurrentQueue<Continuity> Statuses { get; } = new();

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var response = await base.SendAsync(request, cancellationToken);
            if (request.RequestUri!.AbsolutePath.EndsWith("/history/availability", StringComparison.Ordinal) && response.IsSuccessStatusCode)
            {
                await response.Content.LoadIntoBufferAsync(cancellationToken);
                var body = await response.Content.ReadAsStringAsync(cancellationToken);
                Statuses.Enqueue(JsonSerializer.Deserialize<HistoryAvailability>(body, MoavJson.Options)!.ReceiptCoverage.Status);
            }
            return response;
        }
    }
}
