using System.Collections.Concurrent;
using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using Moav.Contracts.Catalog;
using Moav.Contracts.Identity;
using Moav.Contracts.Observations;
using Moav.Contracts.Quality;
using Moav.Contracts.Serialization;

namespace Moav.Client.Internal;

internal sealed partial class ObservationValidator
{
    // Signal IDs are stable across catalog revisions for a given provider and logical type.
    private readonly ConcurrentDictionary<(string Provider, string Signal), SignalDescriptor> known = new();

    public void Remember(IEnumerable<SignalDescriptor> descriptors)
    {
        foreach (var descriptor in descriptors)
        {
            known[(descriptor.ProviderId, descriptor.Id)] = descriptor;
        }
    }

    public bool IsValidStateObservation(SignalObservation? observation, StreamKey stream, string session, long limit = long.MaxValue) =>
        observation is null || (observation.GatewaySessionId == session
            && new StreamKey(observation.ProviderId, observation.EntityId, observation.SignalId) == stream
            && observation.IngestionSequence <= limit && IsValid(observation));

    public bool IsValid(SignalObservation observation) => observation.Availability switch
    {
        Availability.Absent => observation.Value is null,
        Availability.Null => observation.Value is { ValueKind: JsonValueKind.Null },
        Availability.Present => observation.Value is { ValueKind: not (JsonValueKind.Null or JsonValueKind.Undefined) } value
            && (!known.TryGetValue((observation.ProviderId, observation.SignalId), out var descriptor) || Matches(descriptor, value)),
        _ => false,
    };

    // Mirror the gateway logical types without converting precision-sensitive strings to floating point.
    private static bool Matches(SignalDescriptor descriptor, JsonElement value) => descriptor.ValueType switch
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
