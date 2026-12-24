using System.Globalization;
using System.Numerics;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Moav.Client.Internal;

/// <summary>
/// The <c>format</c> assertions of the gateway's validator. A string format applies to strings and a numeric format to
/// numbers. A format the gateway asserts but this client cannot reproduce is a compatibility failure; any other name is an
/// annotation.
/// </summary>
internal static partial class SchemaFormats
{
    public static bool Matches(string? format, JsonElement value) => value.ValueKind switch
    {
        JsonValueKind.String => MatchesText(format, value),
        JsonValueKind.Number => MatchesNumber(format, value),
        _ => true,
    };

    private static bool MatchesText(string? format, JsonElement value) => format switch
    {
        "date-time" => IsDateTime(value.GetString()!),
        "date" => IsDate(value.GetString()!),
        "time" => IsTime(value.GetString()!),
        "uuid" => Guid.TryParseExact(value.GetString(), "D", out var id)
            && string.Equals(id.ToString("D"), value.GetString(), StringComparison.OrdinalIgnoreCase),
        "ipv4" => Ipv4().IsMatch(value.GetString()!),
        "duration" or "email" or "idn-email" or "hostname" or "idn-hostname" or "ipv6" or "uri" or "uri-reference" or "iri"
            or "iri-reference" or "uri-template" or "json-pointer" or "relative-json-pointer" or "regex" => throw Unsupported(format),
        _ => true,
    };

    private static bool MatchesNumber(string? format, JsonElement value) => format switch
    {
        "byte" => IsInteger(value, byte.MinValue, byte.MaxValue),
        "sbyte" => IsInteger(value, sbyte.MinValue, sbyte.MaxValue),
        "int16" => IsInteger(value, short.MinValue, short.MaxValue),
        "uint16" => IsInteger(value, ushort.MinValue, ushort.MaxValue),
        "int32" => IsInteger(value, int.MinValue, int.MaxValue),
        "uint32" => IsInteger(value, uint.MinValue, uint.MaxValue),
        "int64" => IsInteger(value, long.MinValue, long.MaxValue),
        "uint64" => IsInteger(value, ulong.MinValue, ulong.MaxValue),
        "int128" => IsInteger(value, (BigInteger)Int128.MinValue, (BigInteger)Int128.MaxValue),
        "uint128" => IsInteger(value, BigInteger.Zero, (BigInteger)UInt128.MaxValue),
        "decimal" => value.TryGetDecimal(out _),
        "half" => throw Unsupported(format),
        _ => true,
    };

    // The magnitude is checked first so that a huge exponent never becomes a huge BigInteger.
    private static bool IsInteger(JsonElement value, BigInteger minimum, BigInteger maximum) =>
        value.TryGetDouble(out var magnitude)
        && Math.Abs(magnitude) <= 4e38
        && BigInteger.TryParse(
            value.GetRawText(),
            NumberStyles.AllowLeadingSign | NumberStyles.AllowDecimalPoint | NumberStyles.AllowExponent,
            CultureInfo.InvariantCulture,
            out var integer)
        && integer >= minimum
        && integer <= maximum;

    // The gateway accepts a leap second in a date-time only on particular dates, which this client does not reproduce.
    private static bool IsDateTime(string text)
    {
        if (text.Length <= 11 || text[10] is not ('T' or 't') || !IsDate(text[..10]) || !IsTime(text[11..]))
        {
            return false;
        }

        return text.AsSpan(17, 2) is "60"
            ? throw new MoavCompatibilityException("The schema cannot be validated by this client: a date-time with a leap second.")
            : true;
    }

    private static bool IsTime(string text)
    {
        var match = Time().Match(text);
        if (!match.Success || match.Groups["second"].ValueSpan is not "60")
        {
            return match.Success;
        }

        // A leap second exists only at 23:59 UTC.
        var local = (Number(match, "hour") * 60) + Number(match, "minute");
        var offset = match.Groups["sign"].Success ? (Number(match, "offsetHour") * 60) + Number(match, "offsetMinute") : 0;
        var utc = match.Groups["sign"].ValueSpan is "-" ? local + offset : local - offset;
        return (utc + 1440) % 1440 == 1439;
    }

    private static int Number(Match match, string group) => int.Parse(match.Groups[group].ValueSpan, CultureInfo.InvariantCulture);

    // Year 0000 is valid to the gateway and, like 2000, is a leap year; DateOnly starts at year 1.
    private static bool IsDate(string text) => DateOnly.TryParseExact(
        text.StartsWith("0000-", StringComparison.Ordinal) ? "2000" + text[4..] : text,
        "yyyy-MM-dd",
        CultureInfo.InvariantCulture,
        DateTimeStyles.None,
        out _);

    private static MoavCompatibilityException Unsupported(string format) =>
        new($"The schema cannot be validated by this client: unsupported format '{format}'.");

    [GeneratedRegex(
        @"^(?<hour>[01][0-9]|2[0-3]):(?<minute>[0-5][0-9]):(?<second>[0-5][0-9]|60)(\.[0-9]+)?"
        + @"([Zz]|(?<sign>[+-])(?<offsetHour>[01][0-9]|2[0-3]):(?<offsetMinute>[0-5][0-9]))(?![\s\S])")]
    private static partial Regex Time();

    [GeneratedRegex(@"^((25[0-5]|2[0-4][0-9]|1[0-9][0-9]|[1-9]?[0-9])\.){3}(25[0-5]|2[0-4][0-9]|1[0-9][0-9]|[1-9]?[0-9])(?![\s\S])")]
    private static partial Regex Ipv4();
}
