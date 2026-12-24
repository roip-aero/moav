using System.Text.Json;
using Microsoft.Extensions.Time.Testing;
using Moav.Application;
using Moav.Application.Catalog;
using Moav.Application.Ingestion;
using Moav.Application.Live;
using Moav.Contracts.Serialization;
using Moav.Contracts.Subscriptions;
using Moav.Gateway.Hubs;
using Moav.Provider.Abstractions;

static T Fixture<T>(string name) =>
    JsonSerializer.Deserialize<T>(File.ReadAllText(Path.Join(AppContext.BaseDirectory, "fixtures", name)), MoavJson.Options)!;

var request = JsonSerializer.Deserialize<SubscribeSignalsRequest>(Console.In.ReadToEnd(), MoavJson.Options)!;
var catalog = CatalogCompiler.Compile(Fixture<ProviderCatalog>("catalog.json"), "timeline");
var sample = Fixture<IncomingReport>("reports/valid-unit-a-1.json");
var start = sample.SourceTimestamp!.Value.AddSeconds(1);
var clock = new FakeTimeProvider(start);
var options = new IngestionOptions();
var live = new LiveState(catalog, clock, options);
var processor = new IngestionProcessor(catalog, live, clock, options, new IngestionDiagnostics(16), "session-1");
var subscription = live.Subscribe("connection", request).Subscription!;
var interval = TimeSpan.FromMilliseconds(subscription.Delivery.IntervalMs!.Value);
var timeline = new List<object>();

// Check deadlines before admission so the observation at 100 starts the next interval.
for (var at = 0; at <= 200; at++)
{
    var delay = BatchTiming.DelayFor(subscription.OldestPendingSince, subscription.PendingCount, clock.GetUtcNow(), interval, latest: true);
    if (subscription.PendingCount > 0 && delay == TimeSpan.Zero)
    {
        var batch = new SignalBatch("session-1", 1, request.SubscriptionId, 1, timeline.Count + 1, subscription.Drain(500).Observations);
        timeline.Add(new { at, batch });
    }

    if (at is 0 or 50 or 99 or 100 or 199)
    {
        processor.Process(new IncomingReport(sample.ProviderId, sample.EntityId, sample.ReportId, sample.SchemaVersion,
            sample.Data, start.AddMilliseconds(at), sample.SourceSessionId, $"sample-{at}"));
    }

    clock.Advance(TimeSpan.FromMilliseconds(1));
}

Console.WriteLine(JsonSerializer.Serialize(timeline, MoavJson.Options));
