using System.Diagnostics.Metrics;
using System.Text.Json;
using Microsoft.Extensions.Options;
using Moav.Application.Ingestion;
using Moav.Gateway.Composition;
using Moav.Gateway.Runtime;
using Moav.Provider.Abstractions;

namespace Moav.Gateway.Diagnostics;

/// <summary>
/// Meter <c>Moav.Gateway</c>: hub connections, subscriptions, delivery, source activity and history storage. Every label
/// comes from a fixed set (catalog-declared providerId, activity, gap reason, query kind, database); identifiers and
/// payloads are never recorded.
/// </summary>
/// <remarks>
/// Source gaps (a source stopped delivering) and source-disclosed suppression are counted by the <c>source</c>
/// instruments, never as gateway loss (<c>moav.gateway.delivery.lost</c>, <c>moav.ingestion.lost</c>,
/// <c>moav.history.lost</c>).
/// </remarks>
internal sealed partial class GatewayMetrics : IDisposable
{
    /// <summary>Meter name.</summary>
    public const string MeterName = "Moav.Gateway";

    private const string ProviderTag = "moav.provider";
    private const string ActivityTag = "moav.activity";
    private const string ReasonTag = "moav.reason";
    private const string QueryTag = "moav.query";
    private const string DatabaseTag = "moav.database";

    private readonly GatewayRuntime runtime;
    private readonly FailureLimiter limiter;
    private readonly ILogger<GatewayMetrics> logger;
    private readonly Meter meter;
    private readonly Counter<long> batchesSent;
    private readonly Counter<long> observationsLost;
    private readonly Counter<long> gaps;
    private readonly Counter<long> slowConsumers;
    private readonly Counter<long> sourceTransitions;
    private readonly Counter<long> sourceGaps;
    private readonly Histogram<double> batchLatency;
    private readonly Histogram<double> historyBatch;
    private readonly Histogram<double> retention;
    private readonly Histogram<double> query;
    private readonly Lock sourceGate = new();
    private readonly Dictionary<string, SourceActivity> activities = new(StringComparer.Ordinal);
    private long connections;

    public GatewayMetrics(IMeterFactory meterFactory, GatewayRuntime runtime, HistoryRuntime history,
        IOptions<HistoryOptions> historyOptions, IOptions<RequestOptions> requestOptions, FailureLimiter limiter,
        ILogger<GatewayMetrics> logger)
    {
        ArgumentNullException.ThrowIfNull(meterFactory);
        ArgumentNullException.ThrowIfNull(runtime);
        ArgumentNullException.ThrowIfNull(history);
        ArgumentNullException.ThrowIfNull(historyOptions);
        ArgumentNullException.ThrowIfNull(requestOptions);
        this.runtime = runtime;
        this.limiter = limiter;
        this.logger = logger;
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
        batchLatency = meter.CreateHistogram<double>(
            "moav.gateway.delivery.latency", "s", "Time from the oldest observation becoming pending to its batch being sent.");
        gaps = meter.CreateCounter<long>("moav.gateway.delivery.gaps", "{gap}", "Delivery gaps reported to subscribers.");
        slowConsumers = meter.CreateCounter<long>(
            "moav.gateway.delivery.slow_consumers", "{send}", "Sends a consumer did not accept in time.");
        sourceTransitions = meter.CreateCounter<long>(
            "moav.gateway.source.transitions", "{transition}", "Changes of source activity.");
        sourceGaps = meter.CreateCounter<long>(
            "moav.gateway.source.gaps", "{gap}", "Times a source unexpectedly became silent or unavailable.");
        meter.CreateObservableGauge("moav.gateway.source.state", SourceStates, "{source}", "1 for each source's current activity.");
        meter.CreateObservableCounter(
            "moav.gateway.source.suppressed", Suppressed, "{report}", "Reports a source disclosed it did not produce.");
        historyBatch = meter.CreateHistogram<double>("moav.history.batch.duration", "s", "Time to persist one recording batch.");
        retention = meter.CreateHistogram<double>("moav.history.retention.duration", "s", "Time of one retention step.");
        query = meter.CreateHistogram<double>("moav.history.query.duration", "s", "Time to serve one history request.");
        meter.CreateObservableGauge(
            "moav.history.lag",
            () => history.Recorder is { } recorder ? [new Measurement<double>(recorder.Status.Lag.TotalSeconds)] : Array.Empty<Measurement<double>>(),
            "s",
            "Age of the oldest report not yet persisted.");
        meter.CreateObservableGauge(
            "moav.history.queue.depth",
            () => history.Recorder is { } recorder ? [new Measurement<long>(recorder.Status.Depth)] : Array.Empty<Measurement<long>>(),
            "{report}",
            "Reports waiting to be persisted.");
        meter.CreateObservableCounter(
            "moav.history.lost",
            () => history.Recorder is { } recorder ? [new Measurement<long>(recorder.Status.Lost)] : Array.Empty<Measurement<long>>(),
            "{report}",
            "Accepted reports that were not persisted.");
        var historyPath = historyOptions.Value.Enabled ? historyOptions.Value.Path : null;
        var requestPath = requestOptions.Value.Path;
        meter.CreateObservableGauge(
            "moav.gateway.database.size",
            () => DatabaseSizes(historyPath, requestPath),
            "By",
            "Size of each database file including its write-ahead log.");
        runtime.SourcesChanged += ObserveSources;
    }

    public void ConnectionOpened() => Interlocked.Increment(ref connections);

    public void ConnectionClosed() => Interlocked.Decrement(ref connections);

    public void BatchSent(TimeSpan latency)
    {
        batchesSent.Add(1);
        batchLatency.Record(Math.Max(0, latency.TotalSeconds));
    }

    public void ObservationsLost(long count) => observationsLost.Add(count);

    // The reason is a DeliveryGap.Reason constant.
    public void DeliveryGap(string reason) => gaps.Add(1, new KeyValuePair<string, object?>(ReasonTag, reason));

    public void SlowConsumer() => slowConsumers.Add(1);

    public void HistoryBatchWritten(TimeSpan duration) => historyBatch.Record(duration.TotalSeconds);

    public void RetentionApplied(TimeSpan duration) => retention.Record(duration.TotalSeconds);

    // The kind is one of the fixed query kinds.
    public void HistoryQueried(string kind, TimeSpan duration) =>
        query.Record(duration.TotalSeconds, new KeyValuePair<string, object?>(QueryTag, kind));

    /// <summary>Counts and logs activity changes. Stops at shutdown, when every source becomes unavailable on purpose.</summary>
    public void ObserveSources(ProviderHealthSnapshot snapshot)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        var status = runtime.Status.Status;
        if (status is RuntimeStatus.Stopping or RuntimeStatus.Stopped)
        {
            return;
        }

        foreach (var source in snapshot.Sources)
        {
            var provider = Label(source.ProviderId);
            bool gap;
            lock (sourceGate)
            {
                var known = activities.TryGetValue(source.ProviderId, out var previous);
                if (known && previous == source.Activity)
                {
                    continue;
                }

                // Before the catalog is loaded the source cannot be checked against it; observe it again once ready.
                if (provider == IngestionMetrics.UnknownProvider)
                {
                    continue;
                }

                activities[source.ProviderId] = source.Activity;
                gap = known && status == RuntimeStatus.Ready && Interrupted(source.Activity) && !Interrupted(previous);
            }

            var activity = Name(source.Activity);
            sourceTransitions.Add(1, new(ProviderTag, provider), new(ActivityTag, activity));
            if (gap)
            {
                sourceGaps.Add(1, new KeyValuePair<string, object?>(ProviderTag, provider));
            }

            if (limiter.Allow($"source:{provider}:{activity}"))
            {
                LogTransition(logger, provider, activity, source.ChangedAt);
            }
        }
    }

    public void Dispose()
    {
        runtime.SourcesChanged -= ObserveSources;
        meter.Dispose();
    }

    private static bool Interrupted(SourceActivity activity) => activity is SourceActivity.Silent or SourceActivity.Unavailable;

    private static string Name(SourceActivity activity) => JsonNamingPolicy.CamelCase.ConvertName(activity.ToString());

    private string Label(string providerId) =>
        runtime.Data?.Catalog.HasSource(providerId) == true ? providerId : IngestionMetrics.UnknownProvider;

    private List<Measurement<long>> SourceStates()
    {
        List<Measurement<long>> states = [];
        foreach (var source in runtime.Provider?.Health?.Current.Sources ?? [])
        {
            states.Add(new(1, new(ProviderTag, Label(source.ProviderId)), new(ActivityTag, Name(source.Activity))));
        }

        return states;
    }

    private List<Measurement<long>> Suppressed()
    {
        List<Measurement<long>> counts = [];
        foreach (var source in runtime.Provider?.Diagnostics?.GetCounts() ?? [])
        {
            counts.Add(new(source.Suppressed, new KeyValuePair<string, object?>(ProviderTag, Label(source.ProviderId))));
        }

        return counts;
    }

    private static List<Measurement<long>> DatabaseSizes(string? historyPath, string requestPath)
    {
        List<Measurement<long>> sizes = [];
        Add("history", historyPath);
        Add("requests", requestPath);
        return sizes;

        void Add(string database, string? path)
        {
            if (path is null)
            {
                return;
            }

            try
            {
                var file = new FileInfo(path);
                if (!file.Exists)
                {
                    return;
                }

                var log = new FileInfo(path + "-wal");
                sizes.Add(new(file.Length + (log.Exists ? log.Length : 0), new KeyValuePair<string, object?>(DatabaseTag, database)));
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
            {
                // An unreadable file has no size to report; storage health reports the failure.
            }
        }
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Source {ProviderId} is {Activity} since {ChangedAt}")]
    private static partial void LogTransition(ILogger logger, string providerId, string activity, DateTimeOffset changedAt);
}
