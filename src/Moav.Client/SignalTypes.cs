using System.Globalization;
using System.Text.Json;
using Moav.Client.Internal;
using Moav.Contracts.Catalog;
using Moav.Contracts.Observations;
using Moav.Contracts.Serialization;

namespace Moav.Client;

/// <summary>
/// An exact decimal value in its wire text. It may carry more digits than <see cref="decimal"/> holds, so conversion is
/// explicit and checked.
/// </summary>
public readonly record struct DecimalValue(string Text)
{
    /// <summary>Converts only when <see cref="decimal"/> represents the value without rounding.</summary>
    public bool TryToDecimal(out decimal value) =>
        decimal.TryParse(Text, NumberStyles.AllowLeadingSign | NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out value)
        && Canonical(value.ToString(CultureInfo.InvariantCulture)) == Canonical(Text);

    /// <inheritdoc />
    public override string ToString() => Text;

    private static string Canonical(string text)
    {
        var result = text.Contains('.', StringComparison.Ordinal) ? text.TrimEnd('0').TrimEnd('.') : text;
        return result == "-0" ? "0" : result;
    }
}

/// <summary>A UTC timestamp keeping the exact text the gateway sent, next to the parsed instant.</summary>
public readonly record struct TimestampValue(string Text, DateTimeOffset Instant)
{
    /// <inheritdoc />
    public override string ToString() => Text;
}

/// <summary>
/// A logical signal type and its checked accessor. There is no coercion: a type reads only signals declared with exactly
/// <see cref="ValueType"/>. Use the instances on <see cref="SignalTypes"/>.
/// </summary>
public sealed class SignalType<T>
{
    private readonly Func<JsonElement, T> read;

    internal SignalType(LogicalValueType valueType, Func<JsonElement, T> read)
    {
        ValueType = valueType;
        this.read = read;
    }

    /// <summary>The descriptor type this accessor requires.</summary>
    public LogicalValueType ValueType { get; }

    /// <summary>Reads a wire value. False for JSON null and for any representation that is not exactly this type.</summary>
    public bool TryRead(JsonElement element, out T value)
    {
        if (ObservationValidator.Represents(ValueType, element))
        {
            value = read(element);
            return true;
        }

        value = default!;
        return false;
    }
}

/// <summary>The logical value types (contracts.md "Value semantics").</summary>
[System.Diagnostics.CodeAnalysis.SuppressMessage("Naming", "CA1720:Identifier contains type name", Justification = "Members mirror the LogicalValueType names of the wire contract.")]
public static class SignalTypes
{
    /// <summary>32-bit signed integer.</summary>
    public static SignalType<int> Int32 { get; } = new(LogicalValueType.Int32, e => e.GetInt32());

    /// <summary>32-bit unsigned integer.</summary>
    public static SignalType<uint> UInt32 { get; } = new(LogicalValueType.UInt32, e => e.GetUInt32());

    /// <summary>64-bit signed integer, a decimal string on the wire.</summary>
    public static SignalType<long> Int64 { get; } = new(LogicalValueType.Int64, e => long.Parse(e.GetString()!, CultureInfo.InvariantCulture));

    /// <summary>64-bit unsigned integer, a decimal string on the wire.</summary>
    public static SignalType<ulong> UInt64 { get; } = new(LogicalValueType.UInt64, e => ulong.Parse(e.GetString()!, CultureInfo.InvariantCulture));

    /// <summary>Exact decimal.</summary>
    public static SignalType<DecimalValue> Decimal { get; } = new(LogicalValueType.Decimal, e => new(e.GetString()!));

    /// <summary>Single precision number.</summary>
    public static SignalType<float> Float32 { get; } = new(LogicalValueType.Float32, e => (float)e.GetDouble());

    /// <summary>Double precision number.</summary>
    public static SignalType<double> Float64 { get; } = new(LogicalValueType.Float64, e => e.GetDouble());

    /// <summary>Boolean.</summary>
    public static SignalType<bool> Boolean { get; } = new(LogicalValueType.Boolean, e => e.GetBoolean());

    /// <summary>String.</summary>
    public static SignalType<string> String { get; } = new(LogicalValueType.String, e => e.GetString()!);

    /// <summary>UTC timestamp.</summary>
    public static SignalType<TimestampValue> Timestamp { get; } = new(LogicalValueType.Timestamp, e =>
    {
        var text = e.GetString()!;
        UtcTimestamp.TryParse(text, out var instant);
        return new(text, instant);
    });

    /// <summary>Enumeration symbol. Membership is checked against the descriptor.</summary>
    public static SignalType<string> Enum { get; } = new(LogicalValueType.Enum, e => e.GetString()!);

    /// <summary>JSON array.</summary>
    public static SignalType<JsonElement> Array { get; } = new(LogicalValueType.Array, e => e.Clone());

    /// <summary>JSON object.</summary>
    public static SignalType<JsonElement> Object { get; } = new(LogicalValueType.Object, e => e.Clone());
}

/// <summary>Checked accessors for dynamic observations.</summary>
public static class SignalObservationExtensions
{
    /// <summary>
    /// Reads the present value of <paramref name="observation"/>. False when it is null or absent, or its representation is
    /// not <paramref name="type"/>. It does not consult the descriptor; typed reads do.
    /// </summary>
    public static bool TryGetValue<T>(this SignalObservation observation, SignalType<T> type, out T value)
    {
        ArgumentNullException.ThrowIfNull(observation);
        ArgumentNullException.ThrowIfNull(type);
        if (observation.Value is { } element)
        {
            return type.TryRead(element, out value);
        }

        value = default!;
        return false;
    }
}
