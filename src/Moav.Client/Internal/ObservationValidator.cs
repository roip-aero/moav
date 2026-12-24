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

    /// <summary>
    /// The first declared signal of the report whose value in <paramref name="report"/> is present but not a
    /// representation of its type, as far as descriptors are known. Explicit nulls and absences are the schema's concern.
    /// </summary>
    public string? Contradiction(ReportObservation report) =>
        Contradiction(report, known.Values.Where(d => d.ProviderId == report.ProviderId && d.ReportId == report.ReportId));

    public static string? Contradiction(ReportObservation report, IEnumerable<SignalDescriptor> descriptors) =>
        descriptors.FirstOrDefault(d => TryResolve(report.Data, d.ValuePath, out var value)
            && value.ValueKind != JsonValueKind.Null && !Matches(d, value))?.Id;

    /// <summary>Resolves an RFC 6901 JSON Pointer.</summary>
    public static bool TryResolve(JsonElement node, string pointer, out JsonElement value)
    {
        value = node;
        if (pointer.Length == 0)
        {
            return true;
        }

        if (pointer[0] != '/')
        {
            return false;
        }

        foreach (var raw in pointer[1..].Split('/'))
        {
            var token = raw.Replace("~1", "/", StringComparison.Ordinal).Replace("~0", "~", StringComparison.Ordinal);
            if (value.ValueKind == JsonValueKind.Object && value.TryGetProperty(token, out var child))
            {
                value = child;
            }
            else if (value.ValueKind == JsonValueKind.Array && int.TryParse(token, NumberStyles.None, CultureInfo.InvariantCulture, out var index)
                && index < value.GetArrayLength())
            {
                value = value[index];
            }
            else
            {
                return false;
            }
        }

        return true;
    }

    public static bool BelongsTo(SignalObservation? observation, StreamKey stream, string session, long limit = long.MaxValue) =>
        observation is null || (observation.GatewaySessionId == session
            && new StreamKey(observation.ProviderId, observation.EntityId, observation.SignalId) == stream
            && observation.IngestionSequence <= limit);

    public bool IsValidStateObservation(SignalObservation? observation, StreamKey stream, string session, long limit = long.MaxValue) =>
        BelongsTo(observation, stream, session, limit) && (observation is null || IsValid(observation));

    public bool IsValid(SignalObservation observation) => observation.Availability switch
    {
        Availability.Absent => observation.Value is null,
        Availability.Null => observation.Value is { ValueKind: JsonValueKind.Null },
        Availability.Present => observation.Value is { ValueKind: not (JsonValueKind.Null or JsonValueKind.Undefined) } value
            && (!known.TryGetValue((observation.ProviderId, observation.SignalId), out var descriptor) || Matches(descriptor, value)),
        _ => false,
    };

    // Mirror the gateway logical types without converting precision-sensitive strings to floating point.
    public static bool Matches(SignalDescriptor descriptor, JsonElement value) =>
        Represents(descriptor.ValueType, value) && (descriptor.ValueType != LogicalValueType.Enum
            || descriptor.EnumValues is { } members && members.Contains(value.GetString()!, StringComparer.Ordinal));

    public static bool Represents(LogicalValueType type, JsonElement value) => type switch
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
        LogicalValueType.Enum => value.ValueKind == JsonValueKind.String,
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
