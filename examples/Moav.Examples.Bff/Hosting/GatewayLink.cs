using Moav.Client;
using Moav.Examples.Bff.Downstream;
using Moav.Examples.Bff.Subscriptions;

namespace Moav.Examples.Bff.Hosting;

/// <summary>One configured gateway: its single long-lived SDK client and the sharing of subscriptions over it.</summary>
public sealed class GatewayLink(string name, ICommunicationClient client, TimeProvider time)
{
    private readonly Lock sync = new();
    private DateTimeOffset? lastConnected;

    public string Name => name;

    public ICommunicationClient Client => client;

    public SharedSubscriptionManager Subscriptions { get; } = new(client);

    public bool IsConnected => client.Status == ConnectionStatus.Connected;

    public GatewayStatusDto Status()
    {
        var status = client.Status;
        lock (sync)
        {
            if (status == ConnectionStatus.Connected)
            {
                lastConnected = time.GetUtcNow();
            }

            var state = status switch
            {
                ConnectionStatus.Connected => UpstreamState.Live,
                ConnectionStatus.Incompatible => UpstreamState.Incompatible,
                _ => lastConnected is null ? UpstreamState.Disconnected : UpstreamState.Stale,
            };
            return new(name, state, lastConnected);
        }
    }
}
