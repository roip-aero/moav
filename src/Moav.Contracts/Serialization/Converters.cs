using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using Moav.Contracts.Quality;

namespace Moav.Contracts.Serialization;

/// <summary>Reads and writes <see cref="DateTimeOffset"/> using <see cref="UtcTimestamp"/>.</summary>
public sealed class UtcTimestampJsonConverter : JsonConverter<DateTimeOffset>
{
    /// <inheritdoc />
    public override DateTimeOffset Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        if (reader.TokenType != JsonTokenType.String || !UtcTimestamp.TryParse(reader.GetString(), out var value))
        {
            throw new JsonException("Expected an ISO 8601 timestamp string with an explicit UTC offset.");
        }

        return value;
    }

    /// <inheritdoc />
    public override void Write(Utf8JsonWriter writer, DateTimeOffset value, JsonSerializerOptions options) =>
        writer.WriteStringValue(UtcTimestamp.ToWire(value));
}

/// <summary>
/// Writes 64-bit integers as invariant decimal strings and reads only strings, so JavaScript consumers never lose precision.
/// </summary>
public sealed class Int64StringJsonConverter : JsonConverter<long>
{
    /// <inheritdoc />
    public override long Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        if (reader.TokenType == JsonTokenType.String &&
            long.TryParse(reader.GetString(), NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var value))
        {
            return value;
        }

        throw new JsonException("Expected a 64-bit integer encoded as a decimal string.");
    }

    /// <inheritdoc />
    public override void Write(Utf8JsonWriter writer, long value, JsonSerializerOptions options) =>
        writer.WriteStringValue(value.ToString(CultureInfo.InvariantCulture));
}

/// <summary>
/// Keeps an explicit JSON <c>null</c> distinct from a missing property for optional JSON values: a JSON <c>null</c> token is
/// read as a <see cref="JsonElement"/> whose kind is <see cref="JsonValueKind.Null"/>, while a missing property stays C# null
/// (and, with <see cref="JsonIgnoreCondition.WhenWritingNull"/>, is omitted on write).
/// </summary>
public sealed class NullPreservingJsonElementConverter : JsonConverter<JsonElement?>
{
    private static readonly JsonElement NullElement = JsonDocument.Parse("null").RootElement.Clone();

    /// <inheritdoc />
    public override bool HandleNull => true;

    /// <inheritdoc />
    public override JsonElement? Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options) =>
        reader.TokenType == JsonTokenType.Null ? NullElement : JsonElement.ParseValue(ref reader);

    /// <inheritdoc />
    public override void Write(Utf8JsonWriter writer, JsonElement? value, JsonSerializerOptions options)
    {
        if (value is { } element)
        {
            element.WriteTo(writer);
        }
        else
        {
            writer.WriteNullValue();
        }
    }
}

/// <summary>Serializes <see cref="ObservationFlags"/> as an array of camelCase flag names, e.g. <c>["duplicate"]</c>.</summary>
public sealed class ObservationFlagsJsonConverter : JsonConverter<ObservationFlags>
{
    private static readonly (ObservationFlags Flag, string Name)[] Names =
    [
        (ObservationFlags.Duplicate, "duplicate"),
        (ObservationFlags.OutOfOrder, "outOfOrder"),
        (ObservationFlags.OutsideExpectedRange, "outsideExpectedRange"),
        (ObservationFlags.SourceTimeUnavailable, "sourceTimeUnavailable"),
    ];

    /// <inheritdoc />
    public override ObservationFlags Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        if (reader.TokenType != JsonTokenType.StartArray)
        {
            throw new JsonException("Expected an array of flag names.");
        }

        var result = ObservationFlags.None;
        while (reader.Read() && reader.TokenType != JsonTokenType.EndArray)
        {
            var name = reader.TokenType == JsonTokenType.String ? reader.GetString() : null;
            var match = Array.Find(Names, n => string.Equals(n.Name, name, StringComparison.Ordinal));
            if (match.Name is null)
            {
                throw new JsonException($"Unknown observation flag '{name}'.");
            }

            result |= match.Flag;
        }

        return result;
    }

    /// <inheritdoc />
    public override void Write(Utf8JsonWriter writer, ObservationFlags value, JsonSerializerOptions options)
    {
        writer.WriteStartArray();
        foreach (var (flag, name) in Names)
        {
            if (value.HasFlag(flag))
            {
                writer.WriteStringValue(name);
            }
        }

        writer.WriteEndArray();
    }
}
