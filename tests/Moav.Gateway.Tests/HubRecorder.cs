using System.Collections.Concurrent;
using System.Threading.Channels;
using Microsoft.AspNetCore.SignalR.Client;
using Moav.Contracts.Subscriptions;

namespace Moav.Gateway.Tests;

/// <summary>Records hub events per subscription in arrival order.</summary>
internal sealed class HubRecorder
{
    private readonly ConcurrentDictionary<string, Channel<object>> events = new(StringComparer.Ordinal);

    public HubRecorder(HubConnection connection)
    {
        connection.On<SnapshotChunk>(HubNames.Snapshot, chunk => Record(chunk.SubscriptionId, chunk));
        connection.On<SnapshotComplete>(HubNames.SnapshotComplete, complete => Record(complete.SubscriptionId, complete));
        connection.On<SignalBatch>(HubNames.SignalBatch, batch => Record(batch.SubscriptionId, batch));
    }

    /// <summary>Next event of <paramref name="subscriptionId"/>, which must be a <typeparamref name="T"/>.</summary>
    public async Task<T> NextAsync<T>(string subscriptionId)
    {
        var next = await For(subscriptionId).Reader.ReadAsync(TestContext.Current.CancellationToken).AsTask()
            .WaitAsync(ProviderGatewayFactory.HangGuard, TestContext.Current.CancellationToken);
        return Assert.IsType<T>(next);
    }

    /// <summary>True when an event of <paramref name="subscriptionId"/> is already waiting.</summary>
    public bool HasPending(string subscriptionId) => For(subscriptionId).Reader.Count > 0;

    private void Record(string subscriptionId, object item) => For(subscriptionId).Writer.TryWrite(item);

    private Channel<object> For(string subscriptionId) =>
        events.GetOrAdd(subscriptionId, _ => Channel.CreateUnbounded<object>(new UnboundedChannelOptions { SingleReader = true }));
}
