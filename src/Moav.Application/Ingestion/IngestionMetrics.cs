using System.Diagnostics.Metrics;

namespace Moav.Application.Ingestion;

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

    /// <summary>Creates the instruments. <paramref name="queueDepth"/> is observed for the channel depth gauge.</summary>
    public IngestionMetrics(IMeterFactory? meterFactory, Func<int> queueDepth)
    {
        meter = meterFactory?.Create(MeterName) ?? new Meter(MeterName);
        reports = meter.CreateCounter<long>("moav.ingestion.reports", unit: "{report}", description: "Incoming reports by outcome.");
        duplicates = meter.CreateCounter<long>("moav.ingestion.duplicates", unit: "{report}", description: "Reports flagged as duplicates.");
        outOfOrder = meter.CreateCounter<long>("moav.ingestion.out_of_order", unit: "{observation}", description: "Signal observations flagged out of order.");
        meter.CreateObservableGauge("moav.ingestion.queue.depth", queueDepth, unit: "{report}", description: "Reports waiting in the ingestion channel.");
    }

    internal void Accepted(string providerId) => reports.Add(1, new KeyValuePair<string, object?>("moav.provider", providerId), new KeyValuePair<string, object?>("moav.outcome", "accepted"));

    internal void Rejected(string providerId, string code) => reports.Add(1, new KeyValuePair<string, object?>("moav.provider", providerId), new KeyValuePair<string, object?>("moav.outcome", "rejected"), new KeyValuePair<string, object?>("moav.reason", code));

    internal void Duplicate(string providerId) => duplicates.Add(1, new KeyValuePair<string, object?>("moav.provider", providerId));

    internal void OutOfOrder(string providerId, int count) => outOfOrder.Add(count, new KeyValuePair<string, object?>("moav.provider", providerId));

    /// <summary>The meter instance, so tests can listen to this instance only.</summary>
    internal Meter Meter => meter;

    /// <inheritdoc />
    public void Dispose() => meter.Dispose();
}
