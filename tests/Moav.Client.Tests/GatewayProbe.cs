using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Moav.Client.Tests;

/// <summary>
/// Reads the gateway's subscription registries (internal types) by reflection, like Moav.Gateway.Tests LifecycleTests does
/// directly: live-state subscriptions and interested streams, delivery loops and hub connections.
/// </summary>
public sealed class GatewayProbe
{
    private readonly object runtime;
    private readonly object dispatcher;

    private readonly object delivery;

    public GatewayProbe(IServiceProvider services)
    {
        var assembly = typeof(Program).Assembly;
        var options = typeof(IOptions<>).MakeGenericType(assembly.GetType("Moav.Gateway.Hubs.DeliveryOptions", throwOnError: true)!);
        delivery = Get(services.GetRequiredService(options), "Value");
        runtime = services.GetRequiredService(assembly.GetType("Moav.Gateway.Runtime.GatewayRuntime", throwOnError: true)!);
        dispatcher = services.GetRequiredService(assembly.GetType("Moav.Gateway.Hubs.SubscriptionDispatcher", throwOnError: true)!);
    }

    public string GatewaySessionId => (string)Get(runtime, "GatewaySessionId");

    /// <summary>Changes the connection ceiling of the running gateway; 0 refuses every new connection.</summary>
    public void SetConnectionCeiling(int value) => delivery.GetType().GetProperty("MaxConnections")!.SetValue(delivery, value);

    public int SubscriptionCount => (int)Get(Live, "SubscriptionCount");

    public int InterestedStreamCount => (int)Get(Live, "InterestedStreamCount");

    public int ActiveDeliveryLoops => (int)Get(dispatcher, "ActiveDeliveryLoops");

    public int ConnectionCount => (int)Get(dispatcher, "ConnectionCount");

    public bool IsEmpty => SubscriptionCount == 0 && InterestedStreamCount == 0 && ActiveDeliveryLoops == 0 && ConnectionCount == 0;

    public override string ToString() =>
        $"subscriptions={SubscriptionCount}, streams={InterestedStreamCount}, loops={ActiveDeliveryLoops}, connections={ConnectionCount}";

    private object Live => Get(Get(runtime, "Data"), "Live");

    private static object Get(object target, string property) =>
        target.GetType().GetProperty(property)!.GetValue(target) ?? throw new InvalidOperationException($"{property} is null.");
}
