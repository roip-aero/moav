using System.Text.Json;
using Moav.Contracts.Catalog;
using Moav.Contracts.Observations;
using Moav.Contracts.Quality;
using Moav.Contracts.Serialization;
using Moav.Contracts.Subscriptions;

namespace Moav.Contracts.Tests;

public class SerializationTests
{
    private static readonly DateTimeOffset Source = new(2026, 1, 1, 10, 0, 0, 100, TimeSpan.Zero);

    [Fact]
    public void Timestamps_use_utc_with_seven_fractional_digits()
    {
        var value = Source.AddTicks(1);
        var json = JsonSerializer.Serialize(value, MoavJson.Options);
        Assert.Equal("\"2026-01-01T10:00:00.1000001Z\"", json);
        Assert.Equal(value, JsonSerializer.Deserialize<DateTimeOffset>(json, MoavJson.Options));
    }

    [Fact]
    public void Timestamps_with_offsets_are_normalized_to_utc()
    {
        var parsed = JsonSerializer.Deserialize<DateTimeOffset>("\"2026-01-01T12:00:00.5+02:00\"", MoavJson.Options);
        Assert.Equal(TimeSpan.Zero, parsed.Offset);
        Assert.Equal("2026-01-01T10:00:00.5000000Z", UtcTimestamp.ToWire(parsed));
    }

    [Theory]
    [InlineData("\"2026-01-01T10:00:00\"")]
    [InlineData("\"2026-01-01\"")]
    [InlineData("1767261600")]
    [InlineData("\"2026-01-01T10:00:00.12345678Z\"")]
    [InlineData("\"2026-01-01 10:00:00Z\"")]
    [InlineData("\"01/01/2026 10:00:00 +00:00\"")]
    [InlineData("\"2026-01-01T10:00:00.Z\"")]
    [InlineData("\"2026-13-01T10:00:00Z\"")]
    [InlineData("\"2026-01-01T10:00:00+0200\"")]
    [InlineData("\" 2026-01-01T10:00:00Z\"")]
    [InlineData("\"2026-01-01T10:00:00Z\\n\"")]
    [InlineData("\"2026-01-01T10:00:00Z \"")]
    public void Timestamps_without_explicit_offset_are_rejected(string json) =>
        Assert.Throws<JsonException>(() => JsonSerializer.Deserialize<DateTimeOffset>(json, MoavJson.Options));

    [Fact]
    public void Ingestion_sequences_are_decimal_strings_and_keep_full_precision()
    {
        var observation = Observation(long.MaxValue);
        using var doc = JsonDocument.Parse(JsonSerializer.Serialize(observation, MoavJson.Options));
        var sequence = doc.RootElement.GetProperty("ingestionSequence");
        Assert.Equal(JsonValueKind.String, sequence.ValueKind);
        Assert.Equal("9223372036854775807", sequence.GetString());

        var roundTrip = JsonSerializer.Deserialize<SignalObservation>(doc.RootElement.GetRawText(), MoavJson.Options);
        Assert.Equal(long.MaxValue, roundTrip!.IngestionSequence);
    }

    [Fact]
    public void Ingestion_sequence_as_json_number_is_rejected()
    {
        var json = JsonSerializer.Serialize(Observation(5), MoavJson.Options).Replace("\"ingestionSequence\":\"5\"", "\"ingestionSequence\":5", StringComparison.Ordinal);
        Assert.Throws<JsonException>(() => JsonSerializer.Deserialize<SignalObservation>(json, MoavJson.Options));
    }

    [Fact]
    public void Exact_numeric_strings_in_values_survive_a_full_round_trip()
    {
        const string digits = "12345678901234567890.000000000000000001";
        using var doc = JsonDocument.Parse($$"""{"v":"{{digits}}","n":0.1000000000000000055511151231257827}""");

        var decimalObservation = Observation(1) with { Value = doc.RootElement.GetProperty("v") };
        var decimalRoundTrip = JsonSerializer.Deserialize<SignalObservation>(JsonSerializer.Serialize(decimalObservation, MoavJson.Options), MoavJson.Options)!;
        Assert.Equal(JsonValueKind.String, decimalRoundTrip.Value!.Value.ValueKind);
        Assert.Equal(digits, decimalRoundTrip.Value.Value.GetString());

        var numberObservation = Observation(1) with { Value = doc.RootElement.GetProperty("n") };
        var numberRoundTrip = JsonSerializer.Deserialize<SignalObservation>(JsonSerializer.Serialize(numberObservation, MoavJson.Options), MoavJson.Options)!;
        Assert.Equal("0.1000000000000000055511151231257827", numberRoundTrip.Value!.Value.GetRawText());
    }

    [Fact]
    public void Stream_keys_serialize_exactly_their_three_components()
    {
        using var doc = JsonDocument.Parse(JsonSerializer.Serialize(new Identity.StreamKey("example.source", "unit-1", "example.level"), MoavJson.Options));
        Assert.Equal(["providerId", "entityId", "signalId"], doc.RootElement.EnumerateObject().Select(p => p.Name));

        using var noEntity = JsonDocument.Parse(JsonSerializer.Serialize(new Identity.StreamKey("example.source", null, "example.level"), MoavJson.Options));
        Assert.Equal(["providerId", "signalId"], noEntity.RootElement.EnumerateObject().Select(p => p.Name));
    }

    [Fact]
    public void Explicit_null_is_written_as_json_null_and_absence_omits_the_value()
    {
        var explicitNull = Observation(1) with { Value = JsonSerializer.SerializeToElement<object?>(null), Availability = Availability.Null };
        var absent = Observation(1) with { Value = null, Availability = Availability.Absent };

        using var nullDoc = JsonDocument.Parse(JsonSerializer.Serialize(explicitNull, MoavJson.Options));
        Assert.Equal(JsonValueKind.Null, nullDoc.RootElement.GetProperty("value").ValueKind);
        using var absentDoc = JsonDocument.Parse(JsonSerializer.Serialize(absent, MoavJson.Options));
        Assert.False(absentDoc.RootElement.TryGetProperty("value", out _));

        var nullRoundTrip = JsonSerializer.Deserialize<SignalObservation>(nullDoc.RootElement.GetRawText(), MoavJson.Options)!;
        Assert.Equal(JsonValueKind.Null, nullRoundTrip.Value?.ValueKind);
        Assert.Equal(Availability.Null, nullRoundTrip.Availability);
        var absentRoundTrip = JsonSerializer.Deserialize<SignalObservation>(absentDoc.RootElement.GetRawText(), MoavJson.Options)!;
        Assert.Null(absentRoundTrip.Value);
        Assert.Equal(Availability.Absent, absentRoundTrip.Availability);
    }

    [Fact]
    public void Quality_is_camel_case_and_flags_are_an_array()
    {
        var observation = Observation(1) with
        {
            Value = null,
            Availability = Availability.Absent,
            Flags = ObservationFlags.Duplicate | ObservationFlags.SourceTimeUnavailable,
        };
        using var doc = JsonDocument.Parse(JsonSerializer.Serialize(observation, MoavJson.Options));
        var root = doc.RootElement;
        Assert.Equal("absent", root.GetProperty("availability").GetString());
        Assert.Equal("valid", root.GetProperty("validity").GetString());
        Assert.Equal(["duplicate", "sourceTimeUnavailable"], root.GetProperty("flags").EnumerateArray().Select(e => e.GetString()));
        Assert.False(root.TryGetProperty("value", out _), "an absent measurement carries no value property");

        var roundTrip = JsonSerializer.Deserialize<SignalObservation>(root.GetRawText(), MoavJson.Options)!;
        Assert.Equal(observation.Flags, roundTrip.Flags);
        Assert.Null(roundTrip.Value);
    }

    [Fact]
    public void Unknown_flag_names_are_rejected()
    {
        var json = JsonSerializer.Serialize(Observation(1), MoavJson.Options).Replace("\"flags\":[]", "\"flags\":[\"teleported\"]", StringComparison.Ordinal);
        Assert.Throws<JsonException>(() => JsonSerializer.Deserialize<SignalObservation>(json, MoavJson.Options));
    }

    [Theory]
    [InlineData(LogicalValueType.Int32, "int32")]
    [InlineData(LogicalValueType.UInt32, "uint32")]
    [InlineData(LogicalValueType.UInt64, "uint64")]
    [InlineData(LogicalValueType.Float64, "float64")]
    [InlineData(LogicalValueType.Enum, "enum")]
    [InlineData(LogicalValueType.Timestamp, "timestamp")]
    public void Logical_value_types_have_stable_wire_names(LogicalValueType type, string wire)
    {
        Assert.Equal($"\"{wire}\"", JsonSerializer.Serialize(type, MoavJson.Options));
        Assert.Equal(type, JsonSerializer.Deserialize<LogicalValueType>($"\"{wire}\"", MoavJson.Options));
    }

    [Fact]
    public void Enums_as_integers_are_rejected() =>
        Assert.Throws<JsonException>(() => JsonSerializer.Deserialize<Availability>("1", MoavJson.Options));

    [Fact]
    public void Report_observation_matches_the_contract_example()
    {
        using var data = JsonDocument.Parse("""{"summary":{"score":7},"labels":[],"samples":[2,3]}""");
        var report = new ReportObservation(
            ProviderId: "demo.uav-b",
            EntityId: "unit-b",
            ReportId: "b.inspection",
            CatalogRevision: "demo-r1",
            SchemaVersion: 1,
            SourceSessionId: "run-7",
            ObservationId: "sample-42",
            GatewaySessionId: "gw-8",
            IngestionSequence: 183,
            ObservationRef: "occ-183",
            SourceTimestamp: Source,
            ReceivedTimestamp: Source.AddMilliseconds(3),
            Data: data.RootElement.Clone(),
            Validity: Validity.Valid,
            Flags: ObservationFlags.None);

        using var doc = JsonDocument.Parse(JsonSerializer.Serialize(report, MoavJson.Options));
        var root = doc.RootElement;
        Assert.Equal("183", root.GetProperty("ingestionSequence").GetString());
        Assert.Equal("2026-01-01T10:00:00.1000000Z", root.GetProperty("sourceTimestamp").GetString());
        Assert.Equal("2026-01-01T10:00:00.1030000Z", root.GetProperty("receivedTimestamp").GetString());
        Assert.Equal(7, root.GetProperty("data").GetProperty("summary").GetProperty("score").GetInt32());
        foreach (var name in new[] { "providerId", "entityId", "reportId", "catalogRevision", "schemaVersion", "sourceSessionId", "observationId", "gatewaySessionId", "observationRef" })
        {
            Assert.True(root.TryGetProperty(name, out _), $"missing {name}");
        }
    }

    [Fact]
    public void Subscription_request_round_trips_with_defaults()
    {
        const string json = """{"subscriptionId":"s1","streams":[{"providerId":"demo.uav-a","entityId":"unit-a","signalId":"a.level"}]}""";
        var request = JsonSerializer.Deserialize<SubscribeSignalsRequest>(json, MoavJson.Options)!;
        Assert.Equal(DeliveryMode.Latest, request.Delivery);
        Assert.True(request.IncludeSnapshot);
        Assert.Equal(new Identity.StreamKey("demo.uav-a", "unit-a", "a.level"), Assert.Single(request.Streams));
    }

    [Fact]
    public void Subscription_acknowledgement_and_delivery_gap_use_the_wire_conventions()
    {
        var gap = new DeliveryGap("gw-1", 9_007_199_254_740_993, "s1", 1, 4, 12, "queueOverflow", Closed: true);
        using var doc = JsonDocument.Parse(JsonSerializer.Serialize(gap, MoavJson.Options));
        Assert.Equal("9007199254740993", doc.RootElement.GetProperty("generation").GetString());
        Assert.Equal("4", doc.RootElement.GetProperty("afterBatchSequence").GetString());
        Assert.Equal("12", doc.RootElement.GetProperty("lost").GetString());
        Assert.True(doc.RootElement.GetProperty("closed").GetBoolean());
        Assert.Equal(gap, JsonSerializer.Deserialize<DeliveryGap>(doc.RootElement.GetRawText(), MoavJson.Options));
        Assert.Equal("SubscriptionAck", HubNames.SubscriptionAck);
        Assert.Equal("DeliveryGap", HubNames.DeliveryGap);
    }

    private static SignalObservation Observation(long sequence) => new(
        ProviderId: "demo.uav-a",
        EntityId: "unit-a",
        SignalId: "a.level",
        ReportId: "a.overview",
        ObservationRef: "occ-1",
        CatalogRevision: "demo-a-r1",
        GatewaySessionId: "gw-1",
        IngestionSequence: sequence,
        SourceTimestamp: Source,
        ReceivedTimestamp: Source.AddMilliseconds(3),
        EffectiveTimestamp: Source,
        Value: JsonSerializer.SerializeToElement(42),
        Availability: Availability.Present,
        Validity: Validity.Valid,
        Flags: ObservationFlags.None);
}
