using System.Text.Json;
using Moav.Contracts.Catalog;
using Moav.Contracts.Serialization;

namespace Moav.Application.Ingestion;

/// <summary>
/// Checks that a present (non-null) signal value matches its descriptor's logical type: integral numbers within range,
/// finite floating-point numbers, booleans, strings, enum members, arrays and objects. Explicit null is handled by the
/// caller as availability null and never reaches this check.
/// </summary>
internal static class SignalValueValidator
{
    public static bool IsValid(SignalDescriptor descriptor, JsonElement value) => descriptor.ValueType switch
    {
        LogicalValueType.Int32 => IsIntegral(value, int.MinValue, int.MaxValue),
        LogicalValueType.UInt32 => IsIntegral(value, uint.MinValue, uint.MaxValue),
        LogicalValueType.Int64 => IsIntegral(value, long.MinValue, long.MaxValue),
        LogicalValueType.UInt64 => IsIntegral(value, ulong.MinValue, ulong.MaxValue),
        LogicalValueType.Float64 => value.ValueKind == JsonValueKind.Number && value.TryGetDouble(out var d) && double.IsFinite(d),
        LogicalValueType.Float32 => value.ValueKind == JsonValueKind.Number && value.TryGetDouble(out var f) && float.IsFinite((float)f),
        LogicalValueType.Decimal => value.ValueKind == JsonValueKind.Number && value.TryGetDecimal(out _),
        LogicalValueType.Boolean => value.ValueKind is JsonValueKind.True or JsonValueKind.False,
        LogicalValueType.String => value.ValueKind == JsonValueKind.String,
        LogicalValueType.Timestamp => value.ValueKind == JsonValueKind.String && UtcTimestamp.TryParse(value.GetString(), out _),
        LogicalValueType.Enum => value.ValueKind == JsonValueKind.String && descriptor.EnumValues is { } members &&
            members.Contains(value.GetString()!, StringComparer.Ordinal),
        LogicalValueType.Array => value.ValueKind == JsonValueKind.Array,
        LogicalValueType.Object => value.ValueKind == JsonValueKind.Object,
        _ => false,
    };

    private static bool IsIntegral(JsonElement value, decimal min, decimal max) =>
        value.ValueKind == JsonValueKind.Number && value.TryGetDecimal(out var number) &&
        decimal.Truncate(number) == number && number >= min && number <= max;
}
