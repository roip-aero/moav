using System.Globalization;
using System.Numerics;
using Moav.Application.Ingestion;
using Moav.Contracts.Catalog;
using Moav.Contracts.History;
using Moav.Contracts.Quality;
using Point = Moav.Contracts.History.RawItem<Moav.Contracts.Observations.SignalObservation>;

namespace Moav.Application.History.Queries;

/// <summary>Consumes one bucket in raw query order. Equal extrema keep the earliest occurrence.</summary>
public sealed class NumericAccumulator
{
    private Point? first, last, minimum, maximum;
    private ExactDecimal low, high;
    private BigInteger sum;
    private int scale = 28;
    private int total, valid, conforming, invalid, present, explicitNull, duplicate, late, outside, missingTime;

    public void Add(Point item, SignalDescriptor descriptor, CancellationToken token = default)
    {
        token.ThrowIfCancellationRequested();
        var o = item.Observation;
        total++;
        if (o.Validity == Validity.Valid)
        {
            conforming++;
        }

        if (o.Validity == Validity.Invalid)
        {
            invalid++;
        }

        if (o.Availability == Availability.Present)
        {
            present++;
        }

        if (o.Availability == Availability.Null)
        {
            explicitNull++;
        }

        if (o.Flags.HasFlag(ObservationFlags.Duplicate))
        {
            duplicate++;
        }

        if (o.Flags.HasFlag(ObservationFlags.OutOfOrder))
        {
            late++;
        }

        if (o.Flags.HasFlag(ObservationFlags.OutsideExpectedRange))
        {
            outside++;
        }

        if (o.Flags.HasFlag(ObservationFlags.SourceTimeUnavailable))
        {
            missingTime++;
        }

        if (o.Validity != Validity.Valid || o.Availability != Availability.Present ||
            (o.Flags & (ObservationFlags.Duplicate | ObservationFlags.OutOfOrder)) != 0 ||
            o.Value is not { } value)
        {
            return;
        }

        // Round-trip the declared IEEE type before expanding any exponent.
        ExactDecimal number;
        var parsed = descriptor.ValueType switch
        {
            LogicalValueType.Float32 => ExactDecimal.TryParse(value.GetSingle().ToString("R", CultureInfo.InvariantCulture), out number),
            LogicalValueType.Float64 => ExactDecimal.TryParse(value.GetDouble().ToString("R", CultureInfo.InvariantCulture), out number),
            _ => SignalValueValidator.TryGetExactNumber(descriptor, value, out number)
        };
        token.ThrowIfCancellationRequested();
        if (!parsed || number.Digits.Length > 512 || number.PointPosition > 512 ||
            number.Digits.Length - number.PointPosition > 512)
        {
            throw new OverflowException("Numeric buckets support up to 512 significant, integer and fractional digits each.");
        }

        first ??= item;
        last = item;
        if (minimum is null || number < low)
        {
            (minimum, low) = (item, number);
        }

        if (maximum is null || number > high)
        {
            (maximum, high) = (item, number);
        }

        valid++;
        if (number.Digits.Length == 0)
        {
            return;
        }

        int places = checked((int)(number.Digits.Length - number.PointPosition));
        if (places > scale)
        {
            sum *= BigInteger.Pow(10, places - scale);
            scale = places;
        }
        // Every bucket adds thousands of values: parse short ones without BigInteger and reuse the powers of ten.
        var digits = number.Digits.Length <= 18
            ? long.Parse(number.Digits, CultureInfo.InvariantCulture)
            : BigInteger.Parse(number.Digits, CultureInfo.InvariantCulture);
        var units = digits * PowerOfTen(scale - places);
        sum += number.Negative ? -units : units;
    }

    private static readonly BigInteger[] Powers = [.. Enumerable.Range(0, 64).Select(n => BigInteger.Pow(10, n))];

    private static BigInteger PowerOfTen(int exponent) => exponent < Powers.Length ? Powers[exponent] : BigInteger.Pow(10, exponent);

    public NumericBucket Finish(DateTimeOffset from, DateTimeOffset to) =>
        new(from, to, total, valid, new(conforming, invalid, total - conforming - invalid, present, explicitNull,
            total - present - explicitNull, duplicate, late, outside, missingTime),
            valid == 0 ? null : Average(), first, last, minimum, maximum);

    private string Average()
    {
        var units = BigInteger.DivRem(BigInteger.Abs(sum), valid, out var remainder);
        if (2 * remainder > valid || (2 * remainder == valid && !units.IsEven))
        {
            units++;
        }

        if (units.IsZero)
        {
            return "0";
        }

        var digits = units.ToString(CultureInfo.InvariantCulture).PadLeft(scale + 1, '0');
        return (sum.Sign < 0 ? "-" : "") + digits.Insert(digits.Length - scale, ".").TrimEnd('0').TrimEnd('.');
    }
}
