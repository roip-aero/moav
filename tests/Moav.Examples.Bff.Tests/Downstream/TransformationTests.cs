using System.Reflection;
using System.Text.Json;
using Moav.Contracts.Catalog;
using Moav.Contracts.Observations;
using Moav.Contracts.Quality;
using Moav.Examples.Bff.Downstream;

namespace Moav.Examples.Bff.Tests.Downstream;

public sealed class TransformationTests
{
    private static readonly DateTimeOffset Source = new(2026, 1, 1, 10, 0, 0, TimeSpan.Zero);

    private static readonly SignalDescriptor Descriptor = new(
        "src", "sig", "rep", "/value", LogicalValueType.Float64, "Invented depth", "count",
        null, null, new ExpectedRange(0, 10), null, null, [], []);

    private static SignalObservation Observation(
        string? value = "7.25",
        Availability availability = Availability.Present,
        Validity validity = Validity.Valid,
        ObservationFlags flags = ObservationFlags.None) =>
        new("src", "one", "sig", "rep", "ref-1", "r1", "session", 1, Source, Source.AddSeconds(1), Source,
            value is null ? null : JsonElement.Parse(value), availability, validity, flags);

    [Fact]
    public void Keeps_the_selected_value_original_unit_and_source_timestamp()
    {
        var reading = Transformation.ToReading(Observation(), Descriptor);

        Assert.Equal(StreamIds.Encode(new("src", "one", "sig")), reading.Stream);
        Assert.Equal(7.25, reading.Value!.Value.GetDouble());
        Assert.Equal("count", reading.Unit);
        Assert.Equal(Source, reading.SourceTime);
        Assert.Equal(Source.AddSeconds(1), reading.ReceivedTime);
        Assert.Equal(ReadingQuality.Good, reading.Quality);
        Assert.False(reading.OutsideExpectedRange);
    }

    [Theory]
    [InlineData(Availability.Present, Validity.Valid, ObservationFlags.None, Freshness.Fresh, ReadingQuality.Good)]
    [InlineData(Availability.Present, Validity.Valid, ObservationFlags.None, Freshness.Stale, ReadingQuality.Stale)]
    [InlineData(Availability.Present, Validity.Valid, ObservationFlags.Duplicate, Freshness.Fresh, ReadingQuality.Suspect)]
    [InlineData(Availability.Present, Validity.Valid, ObservationFlags.OutOfOrder, Freshness.Fresh, ReadingQuality.Suspect)]
    [InlineData(Availability.Present, Validity.Invalid, ObservationFlags.None, Freshness.Fresh, ReadingQuality.Invalid)]
    [InlineData(Availability.Null, Validity.Valid, ObservationFlags.None, Freshness.Fresh, ReadingQuality.NoValue)]
    [InlineData(Availability.Absent, Validity.Valid, ObservationFlags.None, Freshness.Fresh, ReadingQuality.Missing)]
    public void Maps_quality(Availability availability, Validity validity, ObservationFlags flags, Freshness freshness, ReadingQuality expected) =>
        Assert.Equal(expected, Transformation.ToReading(Observation(availability: availability, validity: validity, flags: flags), Descriptor, freshness).Quality);

    [Fact]
    public void Flags_a_value_outside_the_expected_range_without_rejecting_it()
    {
        var reading = Transformation.ToReading(Observation("12", flags: ObservationFlags.OutsideExpectedRange), Descriptor);

        Assert.True(reading.OutsideExpectedRange);
        Assert.Equal(ReadingQuality.Good, reading.Quality);
    }

    [Fact]
    public void Stream_ids_round_trip_and_reject_garbage()
    {
        var id = StreamIds.Encode(new("src", null, "sig"));

        Assert.True(StreamIds.TryDecode(id, out var key));
        Assert.Equal(new("src", null, "sig"), key);
        Assert.False(StreamIds.TryDecode("not a stream", out _));
        Assert.False(StreamIds.TryDecode("bnVsbA", out _));
    }

    /// <summary>Downstream schemas are made of BCL types and each other: no SDK handles, contracts or storage paths.</summary>
    [Fact]
    public void Downstream_contracts_expose_only_application_types()
    {
        var contracts = typeof(ReadingDto).Assembly.GetExportedTypes()
            .Where(type => type.Namespace == typeof(ReadingDto).Namespace && type.Name.EndsWith("Dto", StringComparison.Ordinal))
            .ToArray();
        Assert.True(contracts.Length >= 6);

        foreach (var property in contracts.SelectMany(type => type.GetProperties(BindingFlags.Public | BindingFlags.Instance)))
        {
            foreach (var type in Leaves(property.PropertyType))
            {
                Assert.True(
                    type.Namespace == typeof(ReadingDto).Namespace || type.Assembly == typeof(string).Assembly || type == typeof(JsonElement),
                    $"{property.DeclaringType!.Name}.{property.Name} exposes {type}.");
            }

            Assert.DoesNotContain("Path", property.Name, StringComparison.Ordinal);
            Assert.DoesNotContain("Subscription", property.Name, StringComparison.Ordinal);
            Assert.DoesNotContain("Provider", property.Name, StringComparison.Ordinal);
        }

        static IEnumerable<Type> Leaves(Type type) =>
            type.IsGenericType ? type.GetGenericArguments().SelectMany(Leaves) : [type];
    }
}
