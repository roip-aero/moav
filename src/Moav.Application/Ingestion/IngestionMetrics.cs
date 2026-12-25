using System.Diagnostics.Metrics;

namespace Moav.Application.Ingestion;

// Pumps and subscriptions can run independently of a processor and its instance meter.
internal static class QueueMetrics
{
    private static readonly Meter Meter = new(IngestionMetrics.MeterName);
    internal static readonly Counter<long> Lost = Meter.CreateCounter<long>("moav.ingestion.lost", "{report}", "Admitted reports evicted from a full ingestion channel.");
    internal static readonly Counter<long> ProducerWaits = Meter.CreateCounter<long>("moav.ingestion.queue.producer_waits", "{wait}", "Writes that waited for ingestion capacity.");
    internal static readonly Counter<long> Overflow = Meter.CreateCounter<long>("moav.subscription.queue.overflow", "{observation}", "Observations evicted from full subscription queues.");
    internal static readonly Counter<long> Shutdown = Meter.CreateCounter<long>("moav.subscription.queue.shutdown", "{queue}", "Subscription queues closed or sealed.");
    internal static readonly Counter<long> Discarded = Meter.CreateCounter<long>("moav.subscription.queue.discarded", "{observation}", "Pending observations discarded at shutdown.");
}

/// <summary>
/// Meter <c>Moav.Ingestion</c>. Labels are limited to a catalog-declared providerId (otherwise <see cref="UnknownProvider"/>),
/// outcome and reason code to keep cardinality bounded;
/// payloads, observation IDs and entity IDs are never used as labels.
/// </summary>
public sealed class IngestionMetrics : IDisposable
{
    /// <summary>Meter name.</summary>
    public const string MeterName = "Moav.Ingestion";

    /// <summary>Provider label used for provider IDs the catalog does not declare.</summary>
    public const string UnknownProvider = "unknown";

    private readonly Meter meter;
    private readonly Counter<long> reports;
    private readonly Counter<long> duplicates;
    private readonly Counter<long> outOfOrder;
    private readonly Counter<long> received;
    private readonly Counter<long> extracted;
    private readonly Histogram<double> queueWait;

    /// <summary>Creates the instruments. <paramref name="queueDepth"/> is observed for the channel depth gauge.</summary>
    public IngestionMetrics(IMeterFactory? meterFactory, Func<int> queueDepth)
    {
        meter = meterFactory?.Create(MeterName) ?? new Meter(MeterName);
        reports = meter.CreateCounter<long>("moav.ingestion.reports", unit: "{report}", description: "Incoming reports by outcome.");
        duplicates = meter.CreateCounter<long>("moav.ingestion.duplicates", unit: "{report}", description: "Reports flagged as duplicates.");
        outOfOrder = meter.CreateCounter<long>("moav.ingestion.out_of_order", unit: "{observation}", description: "Signal observations flagged out of order.");
        received = meter.CreateCounter<long>("moav.ingestion.received", unit: "{report}", description: "Reports taken from the channel by the processor.");
        extracted = meter.CreateCounter<long>("moav.ingestion.extracted", unit: "{observation}", description: "Signal observations extracted from accepted reports.");
        queueWait = meter.CreateHistogram<double>("moav.ingestion.queue.wait", unit: "s", description: "Time from receipt to processing.");
        meter.CreateObservableGauge("moav.ingestion.queue.depth", queueDepth, unit: "{report}", description: "Reports waiting in the ingestion channel.");
    }

    internal void Accepted(string providerId) => reports.Add(1, new KeyValuePair<string, object?>("moav.provider", providerId), new KeyValuePair<string, object?>("moav.outcome", "accepted"));

    internal void Rejected(string providerId, string code) => reports.Add(1, new KeyValuePair<string, object?>("moav.provider", providerId), new KeyValuePair<string, object?>("moav.outcome", "rejected"), new KeyValuePair<string, object?>("moav.reason", code));

    internal void Duplicate(string providerId) => duplicates.Add(1, new KeyValuePair<string, object?>("moav.provider", providerId));

    internal void OutOfOrder(string providerId, int count) => outOfOrder.Add(count, new KeyValuePair<string, object?>("moav.provider", providerId));

    internal void Received(string providerId, TimeSpan waited)
    {
        received.Add(1, new KeyValuePair<string, object?>("moav.provider", providerId));
        queueWait.Record(Math.Max(0, waited.TotalSeconds));
    }

    internal void Extracted(string providerId, int count) => extracted.Add(count, new KeyValuePair<string, object?>("moav.provider", providerId));

    /// <summary>The meter instance, so tests can listen to this instance only.</summary>
    internal Meter Meter => meter;

    /// <inheritdoc />
    public void Dispose() => meter.Dispose();
}
