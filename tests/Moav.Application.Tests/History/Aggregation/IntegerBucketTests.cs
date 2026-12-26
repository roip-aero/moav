using System.Text.Json;
using Moav.Application.History.Queries;
using Moav.Contracts.Catalog;
using Moav.Contracts.History;
using Moav.Contracts.Observations;
using Moav.Contracts.Quality;

namespace Moav.Application.Tests.History.Aggregation;

/// <summary>Integers are summed natively; a number's spelling, and when the first other one arrives, must not show.</summary>
public sealed class IntegerBucketTests
{
    private static readonly SignalDescriptor Descriptor = new("lab.one", "lab.n", "lab.packet", "/n", LogicalValueType.Decimal,
        "n", null, null, null, null, null, null, [], []);

    private static NumericBucket Bucket(params string[] values)
    {
        var bucket = new NumericAccumulator();
        for (var i = 0; i < values.Length; i++)
        {
            var at = DateTimeOffset.UnixEpoch.AddSeconds(i);
            bucket.Add(new(new SignalObservation("lab.one", null, "lab.n", "lab.packet", $"row-{i}", "r1", "gw", i, at, at, at,
                JsonElement.Parse(values[i]), Availability.Present, Validity.Valid, ObservationFlags.None),
                new("lineage", "1"), at, false), Descriptor, TestContext.Current.CancellationToken);
        }
        return bucket.Finish(DateTimeOffset.UnixEpoch, DateTimeOffset.UnixEpoch.AddMinutes(1));
    }

    private static (int, string?, string?, string?) Summary(NumericBucket b) =>
        (b.ValidCount, b.Average, b.Minimum?.Observation.ObservationRef, b.Maximum?.Observation.ObservationRef);

    [Theory]
    // Integers alone, extremes of the 64-bit range and tied extrema that keep the earliest row.
    [InlineData(new[] { "3", "-7", "3", "-7", "0" }, "-1.6", 1, 0)]
    [InlineData(new[] { "9223372036854775807", "9223372036854775807", "-9223372036854775808" }, "3074457345618258602", 2, 0)]
    // A decimal, a string or an integer beyond 64 bits part way through.
    [InlineData(new[] { "4", "1", "2.5", "4.0", "1" }, "2.5", 1, 0)]
    [InlineData(new[] { "-2", "\"10\"", "10", "-2.0" }, "4", 0, 1)]
    [InlineData(new[] { "5", "18446744073709551615", "4" }, "6148914691236517208", 2, 1)]
    [InlineData(new[] { "1e0", "2", "3" }, "2", 0, 2)]
    public void Mixed_spellings_give_the_exact_statistics(string[] values, string average, int minimum, int maximum) =>
        Assert.Equal((values.Length, average, $"row-{minimum}", $"row-{maximum}"), Summary(Bucket(values)));

    [Fact]
    public void An_integer_bucket_equals_the_same_numbers_written_as_decimals()
    {
        var random = new Random(115);
        var numbers = Enumerable.Range(0, 500).Select(_ => random.NextInt64(-1_000_000_000_000, 1_000_000_000_000)).ToArray();
        var integers = numbers.Select(n => n.ToString(System.Globalization.CultureInfo.InvariantCulture)).ToArray();

        Assert.Equal(Summary(Bucket([.. integers.Select(n => n + ".0")])), Summary(Bucket(integers)));
    }
}
