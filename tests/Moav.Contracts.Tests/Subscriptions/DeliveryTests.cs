using System.Text.Json;
using Moav.Contracts.Serialization;
using Moav.Contracts.Subscriptions;

namespace Moav.Contracts.Tests.Subscriptions;

public class DeliveryTests
{
    [Fact]
    public void Version_one_examples_round_trip_and_selections_are_frozen()
    {
        using var doc = JsonDocument.Parse(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "fixtures", "delivery", "v1.json")));
        T Check<T>(string name)
        {
            var example = doc.RootElement.GetProperty(name);
            var value = example.Deserialize<T>(MoavJson.Options)!;
            Assert.True(JsonElement.DeepEquals(example, JsonSerializer.SerializeToElement(value, MoavJson.Options)), name);
            return value;
        }

        var request = Check<SubscribeReportsRequest>(HubNames.SubscribeReports);
        Check<UpdateReportSubscriptionRequest>(HubNames.UpdateReportSubscription);
        Check<UpdateSignalSubscriptionRequest>(HubNames.UpdateSignalSubscription);
        Check<ReportSubscriptionAck>(HubNames.SubscriptionAck);
        Check<ReportSnapshotChunk>(HubNames.Snapshot);
        Check<ReportBatch>(HubNames.ReportBatch);
        var keys = request.Streams.ToList();
        var copy = request with { Streams = keys };
        keys.Clear();
        Assert.Single(copy.Streams);
        Assert.Equal(DeliveryMode.EveryObservation, new SubscribeReportsRequest("r", copy.Streams).Delivery);
    }
}
