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

    public void Add(Point item, SignalDescriptor descriptor)
    {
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
            o.Value is not { } value || !SignalValueValidator.TryGetExactNumber(descriptor, value, out var number))
        {
            return;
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
        var units = BigInteger.Parse(number.Digits, CultureInfo.InvariantCulture) * BigInteger.Pow(10, scale - places);
        sum += number.Negative ? -units : units;
    }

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
