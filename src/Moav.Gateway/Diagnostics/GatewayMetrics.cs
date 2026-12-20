using System.Diagnostics.Metrics;
using Moav.Gateway.Runtime;

namespace Moav.Gateway.Diagnostics;

/// <summary>
/// Meter <c>Moav.Gateway</c>: hub connections, subscriptions, delivered batches and observations lost to subscriber queue
/// overflow. Instruments carry no labels, so cardinality stays bounded; identifiers and payloads are never recorded.
/// </summary>
internal sealed class GatewayMetrics : IDisposable
{
    /// <summary>Meter name.</summary>
    public const string MeterName = "Moav.Gateway";

    private readonly Meter meter;
    private readonly Counter<long> batchesSent;
    private readonly Counter<long> observationsLost;
    private long connections;

    public GatewayMetrics(IMeterFactory meterFactory, GatewayRuntime runtime)
    {
        ArgumentNullException.ThrowIfNull(meterFactory);
        ArgumentNullException.ThrowIfNull(runtime);
        meter = meterFactory.Create(MeterName);
        meter.CreateObservableGauge(
            "moav.gateway.hub.connections",
            () => Interlocked.Read(ref connections),
            unit: "{connection}",
            description: "Open hub connections.");
        meter.CreateObservableGauge(
            "moav.gateway.subscriptions",
            () => runtime.Data?.Live.SubscriptionCount ?? 0,
            unit: "{subscription}",
            description: "Registered live subscriptions.");
        batchesSent = meter.CreateCounter<long>(
            "moav.gateway.delivery.batches",
            unit: "{batch}",
            description: "Signal batches sent to subscribers.");
        observationsLost = meter.CreateCounter<long>(
            "moav.gateway.delivery.lost",
            unit: "{observation}",
            description: "Observations dropped by subscriber queue overflow.");
    }

    public void ConnectionOpened() => Interlocked.Increment(ref connections);

    public void ConnectionClosed() => Interlocked.Decrement(ref connections);

    public void BatchSent() => batchesSent.Add(1);

    public void ObservationsLost(long count) => observationsLost.Add(count);

    public void Dispose() => meter.Dispose();
}
