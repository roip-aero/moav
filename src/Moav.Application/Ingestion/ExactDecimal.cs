using System.Globalization;
using System.Numerics;

namespace Moav.Application.Ingestion;

/// <summary>
/// An exact decimal number for comparisons without rounding: <c>0.Digits × 10^PointPosition</c>, with
/// <see cref="Digits"/> free of leading and trailing zeros (empty for zero). Parsed from JSON number or invariant decimal
/// text and built exactly from <see cref="double"/> bounds, so values beyond IEEE 754's exact range compare correctly.
/// </summary>
internal readonly struct ExactDecimal : IComparable<ExactDecimal>, IEquatable<ExactDecimal>
{
    // Exponents are clamped: any finite double bound lies within 10^±400, so this keeps every comparison exact.
    private const long ExponentClamp = 1_000_000;

    private ExactDecimal(bool negative, string digits, long pointPosition)
    {
        Digits = digits;
        Negative = negative && digits.Length > 0;
        PointPosition = digits.Length > 0 ? pointPosition : 0;
    }

    /// <summary>Significant digits without leading or trailing zeros; empty for zero.</summary>
    public string Digits => field ?? string.Empty;

    /// <summary>True for a value below zero.</summary>
    public bool Negative { get; }

    /// <summary>Position of the decimal point relative to the first significant digit.</summary>
    public long PointPosition { get; }

    /// <summary>Compares two values.</summary>
    public static bool operator <(ExactDecimal left, ExactDecimal right) => left.CompareTo(right) < 0;

    /// <summary>Compares two values.</summary>
    public static bool operator >(ExactDecimal left, ExactDecimal right) => left.CompareTo(right) > 0;

    /// <summary>Compares two values.</summary>
    public static bool operator <=(ExactDecimal left, ExactDecimal right) => left.CompareTo(right) <= 0;

    /// <summary>Compares two values.</summary>
    public static bool operator >=(ExactDecimal left, ExactDecimal right) => left.CompareTo(right) >= 0;

    /// <summary>Equality.</summary>
    public static bool operator ==(ExactDecimal left, ExactDecimal right) => left.Equals(right);

    /// <summary>Inequality.</summary>
    public static bool operator !=(ExactDecimal left, ExactDecimal right) => !left.Equals(right);

    /// <summary>
    /// Parses JSON number grammar (<c>-?int(.frac)?([eE][+-]?digits)?</c>), which includes the invariant decimal strings
    /// of int64, uint64 and decimal values.
    /// </summary>
    public static bool TryParse(string? text, out ExactDecimal value)
    {
        value = default;
        if (string.IsNullOrEmpty(text))
        {
            return false;
        }

        var i = 0;
        var negative = text[0] == '-';
        if (negative)
        {
            i++;
        }

        var intStart = i;
        while (i < text.Length && char.IsAsciiDigit(text[i]))
        {
            i++;
        }

        var integer = text[intStart..i];
        if (integer.Length == 0)
        {
            return false;
        }

        var fraction = string.Empty;
        if (i < text.Length && text[i] == '.')
        {
            var fracStart = ++i;
            while (i < text.Length && char.IsAsciiDigit(text[i]))
            {
                i++;
            }

            fraction = text[fracStart..i];
            if (fraction.Length == 0)
            {
                return false;
            }
        }

        long exponent = 0;
        if (i < text.Length && (text[i] == 'e' || text[i] == 'E'))
        {
            i++;
            var expNegative = false;
            if (i < text.Length && (text[i] == '+' || text[i] == '-'))
            {
                expNegative = text[i] == '-';
                i++;
            }

            var expStart = i;
            while (i < text.Length && char.IsAsciiDigit(text[i]))
            {
                exponent = Math.Min(exponent * 10 + (text[i] - '0'), ExponentClamp);
                i++;
            }

            if (i == expStart)
            {
                return false;
            }

            exponent = expNegative ? -exponent : exponent;
        }

        if (i != text.Length)
        {
            return false;
        }

        value = Normalize(negative, integer + fraction, integer.Length + exponent);
        return true;
    }

    /// <summary>The exact value of a finite <see cref="double"/>.</summary>
    public static ExactDecimal FromDouble(double number)
    {
        if (!double.IsFinite(number))
        {
            throw new ArgumentOutOfRangeException(nameof(number), "Only finite values have an exact decimal form.");
        }

        if (number == 0)
        {
            return default;
        }

        var bits = BitConverter.DoubleToInt64Bits(number);
        var negative = bits < 0;
        var biased = (int)((bits >> 52) & 0x7FF);
        var mantissa = bits & 0xF_FFFF_FFFF_FFFFL;
        int binaryExponent;
        if (biased == 0)
        {
            binaryExponent = -1074; // Subnormal.
        }
        else
        {
            mantissa |= 1L << 52;
            binaryExponent = biased - 1075;
        }

        // m × 2^e: for e < 0 it equals (m × 5^-e) × 10^e exactly.
        BigInteger coefficient;
        long decimalExponent;
        if (binaryExponent >= 0)
        {
            coefficient = new BigInteger(mantissa) << binaryExponent;
            decimalExponent = 0;
        }
        else
        {
            coefficient = new BigInteger(mantissa) * BigInteger.Pow(5, -binaryExponent);
            decimalExponent = binaryExponent;
        }

        var digits = coefficient.ToString(CultureInfo.InvariantCulture);
        return Normalize(negative, digits, digits.Length + decimalExponent);
    }

    /// <inheritdoc/>
    public int CompareTo(ExactDecimal other)
    {
        var sign = Sign;
        if (sign != other.Sign)
        {
            return sign.CompareTo(other.Sign);
        }

        if (sign == 0)
        {
            return 0;
        }

        var magnitude = PointPosition != other.PointPosition
            ? PointPosition.CompareTo(other.PointPosition)
            : Math.Sign(string.CompareOrdinal(Digits, other.Digits)); // No trailing zeros: a proper prefix is smaller.
        return sign > 0 ? magnitude : -magnitude;
    }

    /// <inheritdoc/>
    public bool Equals(ExactDecimal other) => CompareTo(other) == 0;

    /// <inheritdoc/>
    public override bool Equals(object? obj) => obj is ExactDecimal other && Equals(other);

    /// <inheritdoc/>
    public override int GetHashCode() => HashCode.Combine(Negative, Digits, PointPosition);

    /// <inheritdoc/>
    public override string ToString() => Digits.Length == 0
        ? "0"
        : string.Create(CultureInfo.InvariantCulture, $"{(Negative ? "-" : string.Empty)}0.{Digits}e{PointPosition}");

    private int Sign => Digits.Length == 0 ? 0 : Negative ? -1 : 1;

    private static ExactDecimal Normalize(bool negative, string digits, long pointPosition)
    {
        var start = 0;
        while (start < digits.Length && digits[start] == '0')
        {
            start++;
        }

        var end = digits.Length;
        while (end > start && digits[end - 1] == '0')
        {
            end--;
        }

        return new ExactDecimal(negative, digits[start..end], Math.Clamp(pointPosition - start, -2 * ExponentClamp, 2 * ExponentClamp));
    }
}
