using System.Text.Json;
using Moav.Application.History.Queries;
using Moav.Contracts.Catalog;
using Moav.Contracts.History;
using Moav.Contracts.Observations;
using Moav.Contracts.Quality;

namespace Moav.Application.Tests.History.Aggregation;

public sealed class BucketTests
{
    private static readonly DateTimeOffset Start = DateTimeOffset.UnixEpoch;

    private static SignalDescriptor Descriptor(LogicalValueType type) =>
        new("test.one", "test.value", "test.report", "/value", type, "Value", null, null, null, null, null, null, [], []);

    private static RawItem<SignalObservation> Point(string? text, string id, Validity validity = Validity.Valid,
        Availability availability = Availability.Present, ObservationFlags flags = ObservationFlags.None) =>
        new(new("test.one", "a", "test.value", "test.report", id, "r1", "gateway", 1, Start, Start, Start,
            availability == Availability.Absent ? null : JsonSerializer.SerializeToElement(text), availability, validity, flags),
            new("lineage", id), Start, false);

    [Theory]
    [InlineData(LogicalValueType.Float64, "1e-10000", "0")]
    [InlineData(LogicalValueType.Float32, "16777217", "16777216")]
    public void StatisticsUseDeclaredFloatingPrecision(LogicalValueType type, string literal, string expected)
    {
        var bucket = new NumericAccumulator();
        var point = Point(null, "sample");
        bucket.Add(point with { Observation = point.Observation with { Value = JsonElement.Parse(literal) } }, Descriptor(type), TestContext.Current.CancellationToken);
        Assert.Equal(expected, bucket.Finish(Start, Start.AddSeconds(1)).Average);
    }

    [Fact]
    public void ExcessiveDecimalPrecisionFailsExplicitly()
    {
        var bucket = new NumericAccumulator();
        var cancelled = new CancellationToken(true);
        Assert.Throws<OperationCanceledException>(() => bucket.Add(Point("1", "sample"), Descriptor(LogicalValueType.Decimal), cancelled));
        Assert.Throws<OverflowException>(() => bucket.Add(Point(new string('9', 513), "sample"), Descriptor(LogicalValueType.Decimal), TestContext.Current.CancellationToken));
    }

    [Fact]
    public void AverageRoundsOnceAndTiedExtremaKeepEarliestParents()
    {
        var path = Path.Combine(AppContext.BaseDirectory, "fixtures", "history-aggregation", "precision.json");
        foreach (var row in JsonElement.Parse(File.ReadAllText(path)).EnumerateArray())
        {
            var descriptor = Descriptor(Enum.Parse<LogicalValueType>(row[0].GetString()!));
            var bucket = new NumericAccumulator();
            bucket.Add(Point(row[1].GetString(), "first"), descriptor, TestContext.Current.CancellationToken);
            bucket.Add(Point(row[2].GetString(), "peak"), descriptor, TestContext.Current.CancellationToken);
            bucket.Add(Point(row[1].GetString(), "repeat"), descriptor, TestContext.Current.CancellationToken);
            bucket.Add(Point(row[2].GetString(), "last"), descriptor, TestContext.Current.CancellationToken);
            var result = bucket.Finish(Start, Start.AddSeconds(1));
            Assert.Equal(row[3].GetString(), result.Average);
            Assert.Equal("first", result.Minimum!.Observation.ObservationRef);
            Assert.Equal("peak", result.Maximum!.Observation.ObservationRef);
            Assert.Equal("last", result.Last!.Observation.ObservationRef);
        }
    }

    [Fact]
    public void QualityCountsOverlapWithoutWeightingInvalidOrDuplicateSamples()
    {
        var descriptor = Descriptor(LogicalValueType.Int64);
        var bucket = new NumericAccumulator();
        bucket.Add(Point("2", "a"), descriptor, TestContext.Current.CancellationToken);
        bucket.Add(Point("10", "b", flags: ObservationFlags.OutsideExpectedRange), descriptor, TestContext.Current.CancellationToken);
        bucket.Add(Point("4", "c"), descriptor, TestContext.Current.CancellationToken);
        bucket.Add(Point("90", "d", Validity.Invalid), descriptor, TestContext.Current.CancellationToken);
        bucket.Add(Point(null, "e", availability: Availability.Null), descriptor, TestContext.Current.CancellationToken);
        bucket.Add(Point(null, "f", availability: Availability.Absent), descriptor, TestContext.Current.CancellationToken);
        bucket.Add(Point("10", "g", flags: ObservationFlags.Duplicate), descriptor, TestContext.Current.CancellationToken);
        var result = bucket.Finish(Start, Start.AddMinutes(1));
        Assert.Equal(7, result.TotalCount);
        Assert.Equal(3, result.ValidCount);
        Assert.Equal(new QualityCounts(6, 1, 0, 5, 1, 1, 1, 0, 1, 0), result.QualityCounts);
        Assert.Equal("5.3333333333333333333333333333", result.Average);
    }
}
