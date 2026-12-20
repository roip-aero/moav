using System.Globalization;
using System.Text.RegularExpressions;

namespace Moav.Contracts.Serialization;

/// <summary>
/// Wire representation of timestamps: ISO 8601 UTC with seven fractional digits and a trailing <c>Z</c>,
/// for example <c>2026-01-01T10:00:00.1000000Z</c>. Seven digits is the full precision of <see cref="DateTimeOffset"/>.
/// </summary>
public static partial class UtcTimestamp
{
    /// <summary>Exact format used on the wire.</summary>
    public const string Format = "yyyy-MM-dd'T'HH:mm:ss.fffffff'Z'";

    /// <summary>Formats a timestamp in the canonical wire form, converting to UTC.</summary>
    public static string ToWire(DateTimeOffset value) => value.UtcDateTime.ToString(Format, CultureInfo.InvariantCulture);

    /// <summary>Maximum fractional-second digits representable without loss (100 ns ticks).</summary>
    public const int MaxFractionalDigits = 7;

    /// <summary>
    /// Strictly parses an ISO 8601 extended timestamp <c>YYYY-MM-DDTHH:MM:SS[.f{1,7}](Z|±HH:MM)</c> and normalizes it to UTC.
    /// Strings without an explicit offset are rejected because their meaning would depend on the reader's time zone.
    /// More than seven fractional digits are rejected rather than rounded, so precision is never silently lost.
    /// </summary>
    public static bool TryParse(string? text, out DateTimeOffset value)
    {
        value = default;
        if (string.IsNullOrEmpty(text) || !IsoPattern().IsMatch(text))
        {
            return false;
        }

        if (!DateTimeOffset.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var parsed))
        {
            return false;
        }

        value = parsed.ToUniversalTime();
        return true;
    }

    [GeneratedRegex(@"^\d{4}-\d{2}-\d{2}T\d{2}:\d{2}:\d{2}(\.\d{1,7})?(Z|[+-]\d{2}:\d{2})\z", RegexOptions.CultureInvariant, matchTimeoutMilliseconds: 100)]
    private static partial Regex IsoPattern();
}
