using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using Moav.Contracts.Catalog;
using Moav.Contracts.Serialization;

namespace Moav.Application.Ingestion;

/// <summary>
/// Checks that a present (non-null) signal value matches its descriptor's logical type on the wire (contracts.md "Value
/// semantics"), using the original representation and never rounding. Explicit null is handled by the caller as
/// availability null and never reaches this check.
/// </summary>
/// <remarks>
/// <para>Int32 and UInt32 are JSON numbers written as plain integer literals: a fraction or exponent form (<c>3.0</c>,
/// <c>1e2</c>) is rejected even when its value is integral, because accepting it would require numeric normalization that
/// the cross-language SDKs do not share.</para>
/// <para>Int64, UInt64 and exact decimal are invariant decimal strings, range-checked exactly, and are delivered unchanged.</para>
/// </remarks>
internal static partial class SignalValueValidator
{
    public static bool IsValid(SignalDescriptor descriptor, JsonElement value) => descriptor.ValueType switch
    {
        LogicalValueType.Int32 => value.ValueKind == JsonValueKind.Number && IsPlainInteger(value) && value.TryGetInt32(out _),
        LogicalValueType.UInt32 => value.ValueKind == JsonValueKind.Number && IsPlainInteger(value) && value.TryGetUInt32(out _),
        LogicalValueType.Int64 => TryGetString(value, out var i64) && SignedInteger().IsMatch(i64) &&
            long.TryParse(i64, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out _),
        LogicalValueType.UInt64 => TryGetString(value, out var u64) && UnsignedInteger().IsMatch(u64) &&
            ulong.TryParse(u64, NumberStyles.None, CultureInfo.InvariantCulture, out _),
        LogicalValueType.Decimal => TryGetString(value, out var dec) && InvariantDecimal().IsMatch(dec),
        LogicalValueType.Float64 => value.ValueKind == JsonValueKind.Number && value.TryGetDouble(out var d) && double.IsFinite(d),
        LogicalValueType.Float32 => value.ValueKind == JsonValueKind.Number && value.TryGetDouble(out var f) && float.IsFinite((float)f),
        LogicalValueType.Boolean => value.ValueKind is JsonValueKind.True or JsonValueKind.False,
        LogicalValueType.String => value.ValueKind == JsonValueKind.String,
        LogicalValueType.Timestamp => value.ValueKind == JsonValueKind.String && UtcTimestamp.TryParse(value.GetString(), out _),
        LogicalValueType.Enum => value.ValueKind == JsonValueKind.String && descriptor.EnumValues is { } members &&
            members.Contains(value.GetString()!, StringComparer.Ordinal),
        LogicalValueType.Array => value.ValueKind == JsonValueKind.Array,
        LogicalValueType.Object => value.ValueKind == JsonValueKind.Object,
        _ => false,
    };

    /// <summary>
    /// Exact numeric value of a valid number or precision-sensitive decimal string, from its original text (never via
    /// <see cref="double"/>), for expected-range flags.
    /// </summary>
    public static bool TryGetExactNumber(SignalDescriptor descriptor, JsonElement value, out ExactDecimal number)
    {
        number = default;
        return value.ValueKind switch
        {
            JsonValueKind.Number => ExactDecimal.TryParse(value.GetRawText(), out number),
            JsonValueKind.String when descriptor.ValueType is LogicalValueType.Int64 or LogicalValueType.UInt64 or LogicalValueType.Decimal =>
                ExactDecimal.TryParse(value.GetString(), out number),
            _ => false,
        };
    }

    private static bool IsPlainInteger(JsonElement value) => SignedInteger().IsMatch(value.GetRawText());

    private static bool TryGetString(JsonElement value, out string text)
    {
        text = value.ValueKind == JsonValueKind.String ? value.GetString()! : string.Empty;
        return value.ValueKind == JsonValueKind.String;
    }

    [GeneratedRegex(@"^(0|-?[1-9][0-9]*)\z", RegexOptions.CultureInvariant)]
    private static partial Regex SignedInteger();

    [GeneratedRegex(@"^(0|[1-9][0-9]*)\z", RegexOptions.CultureInvariant)]
    private static partial Regex UnsignedInteger();

    [GeneratedRegex(@"^-?(0|[1-9][0-9]*)(\.[0-9]+)?\z", RegexOptions.CultureInvariant)]
    private static partial Regex InvariantDecimal();
}
