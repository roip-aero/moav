using System.Net;
using System.Text.Json;
using Moav.Contracts.Identity;
using Moav.Contracts.Observations;
using Moav.Contracts.Quality;
using Moav.Contracts.Serialization;
using static Moav.Client.Tests.ValueSemanticsTests;

namespace Moav.Client.Tests;

public sealed class QualityFixtureTests
{
    [Fact]
    public async Task Arrival_flags_and_current_freshness_follow_the_quality_timeline()
    {
        var timeline = JsonElement.Parse(Read("timeline"));
        var wire = JsonElement.Parse(Read("quality"));
        var arrivals = wire.GetProperty("arrivals");
        var snapshots = wire.GetProperty("snapshots");
        var ct = TestContext.Current.CancellationToken;
        var key = new StreamKey(timeline.GetProperty("providerId").GetString()!, timeline.GetProperty("entityId").GetString(),
            timeline.GetProperty("signalId").GetString()!);
        var response = wire.GetProperty("catalog").GetRawText();
        using var http = new HttpClient(new FakeHandler((_, _) => FakeHandler.Json(HttpStatusCode.OK, response)));
        await using var client = new CommunicationClient(new CommunicationClientOptions { BaseAddress = new Uri("http://gateway.test/") }, http);
        await client.GetCatalogAsync(cancellationToken: ct);
        JsonElement? Arrival(JsonElement number) => number.ValueKind == JsonValueKind.Null ? null : arrivals[number.GetInt32() - 1];
        var index = 0;
        var stepIndex = 0;
        foreach (var step in timeline.GetProperty("steps").EnumerateArray())
        {
            if (step.TryGetProperty("admit", out var admit))
            {
                var observation = arrivals[index++].Deserialize<SignalObservation>(MoavJson.Options)!;
                Assert.Equal(timeline.GetProperty("providerId").GetString(), observation.ProviderId);
                Assert.Equal(timeline.GetProperty("entityId").GetString(), observation.EntityId);
                Assert.Equal(timeline.GetProperty("signalId").GetString(), observation.SignalId);
                Assert.Equal(step.GetProperty("at").GetDateTimeOffset(), observation.ReceivedTimestamp);
                Assert.Equal(Validity.Valid, observation.Validity);
                Assert.Equal(Enum.Parse<ObservationFlags>(step.GetProperty("signalFlags").GetString()!), observation.Flags);
                if (admit.GetProperty("data").TryGetProperty("f64", out var value))
                {
                    Assert.True(JsonElement.DeepEquals(value, observation.Value!.Value));
                    Assert.Equal(value.ValueKind == JsonValueKind.Null ? Availability.Null : Availability.Present, observation.Availability);
                }
                else
                {
                    Assert.Null(observation.Value);
                    Assert.Equal(Availability.Absent, observation.Availability);
                }
            }

            var expected = step.GetProperty("expected");
            var snapshot = snapshots[stepIndex++];
            var item = new
            {
                key.ProviderId,
                key.EntityId,
                signalId = key.Id,
                evaluatedAt = step.GetProperty("at"),
                freshness = snapshot.GetProperty("freshness"),
                latest = Arrival(snapshot.GetProperty("latest")),
                lastValid = Arrival(snapshot.GetProperty("lastValid")),
            };
            response = JsonSerializer.Serialize(new { gatewaySessionId = "session", catalogRevision = "lab-r2", items = new[] { item } }, MoavJson.Options);
            var state = Assert.Single((await client.QueryCurrentSignalsAsync([key], ct)).Items);

            Assert.Equal(expected.GetProperty("signal").Deserialize<long?>(), state.Latest?.IngestionSequence);
            Assert.Equal(expected.GetProperty("lastValid").Deserialize<long?>(), state.LastValid?.IngestionSequence);
            Assert.Equal(expected.GetProperty("freshness").GetString(), state.Freshness.ToString());
            Assert.Equal(expected.GetProperty("availability").GetString(), state.Latest?.Availability.ToString());
        }

        Assert.Equal(arrivals.GetArrayLength(), index);
        Assert.Equal(snapshots.GetArrayLength(), stepIndex);
    }

    [Fact]
    public async Task Provider_scoped_siblings_preserve_fixed_indices_false_and_zero()
    {
        var ct = TestContext.Current.CancellationToken;
        var fixture = JsonElement.Parse(Read("structured"));
        var handler = new FakeHandler((_, attempt) => FakeHandler.Json(HttpStatusCode.OK,
            fixture.GetProperty(attempt == 1 ? "catalog" : "current").GetRawText()));
        using var http = new HttpClient(handler);
        await using var client = new CommunicationClient(new CommunicationClientOptions { BaseAddress = new Uri("http://gateway.test/") }, http);
        var manifest = await client.GetCatalogAsync(cancellationToken: ct);
        Assert.Equal(["/samples", "/samples/1/n", "/ready", "/zero"], manifest.Signals.Select(d => d.ValuePath));
        StreamKey[] keys =
        [
            new("lab.sky", null, "sky.samples"),
            new("lab.sky", null, "sky.second"),
            new("lab.sky", null, "sky.ready"),
            new("lab.sky", null, "sky.zero"),
        ];
        var result = await client.QueryCurrentSignalsAsync(keys, ct);
        Assert.Equal("lab-r2", result.CatalogRevision);
        var streams = JsonElement.Parse(handler.Requests.Last().Body!).GetProperty("streams");
        Assert.All(result.Items, (state, i) =>
        {
            Assert.False(streams[i].TryGetProperty("entityId", out _));
            Assert.Equal(keys[i].Id, streams[i].GetProperty("signalId").GetString());
            Assert.Null(state.EntityId);
            Assert.Equal(Freshness.Unknown, state.Freshness);
            var observation = Assert.IsType<SignalObservation>(state.Latest);
            Assert.Equal(keys[i], new StreamKey(observation.ProviderId, observation.EntityId, observation.SignalId));
            Assert.Equal(manifest.Revision, observation.CatalogRevision);
            Assert.Equal("sky.report", observation.ReportId);
            Assert.Equal("parent-42", observation.ObservationRef);
            Assert.Equal(Availability.Present, observation.Availability);
        });

        var observations = result.Items.Select(item => item.Latest!).ToArray();
        Assert.True(JsonElement.DeepEquals(JsonElement.Parse("""[{"n":3},{"n":7}]"""), observations[0].Value!.Value));
        Assert.Equal(7, observations[1].Value!.Value.GetInt32());
        Assert.False(observations[2].Value!.Value.GetBoolean());
        Assert.Equal(0, observations[3].Value!.Value.GetInt32());
        Assert.Equal([Validity.Valid, Validity.Valid, Validity.Unknown, Validity.Invalid], observations.Select(o => o.Validity));
        Assert.Equal(ObservationFlags.OutsideExpectedRange | ObservationFlags.SourceTimeUnavailable, observations[3].Flags);
    }
}
