using System.Text.Json.Serialization;

namespace Moav.Contracts.Catalog;

/// <summary>Logical value types and their wire representation (contracts.md "Value semantics").</summary>
[global::System.Diagnostics.CodeAnalysis.SuppressMessage("Naming", "CA1720:Identifier contains type name", Justification = "Members name the logical wire types defined by the specification.")]
public enum LogicalValueType
{
    /// <summary>JSON true or false.</summary>
    Boolean,

    /// <summary>JSON string.</summary>
    String,

    /// <summary>Symbolic enum carried as a JSON string from <see cref="SignalDescriptor.EnumValues"/>.</summary>
    Enum,

    /// <summary>Range-checked JSON number.</summary>
    Int32,

    /// <summary>Range-checked JSON number.</summary>
    [JsonStringEnumMemberName("uint32")]
    UInt32,

    /// <summary>Finite, range-checked JSON number.</summary>
    Float32,

    /// <summary>Finite JSON number.</summary>
    Float64,

    /// <summary>Invariant decimal string.</summary>
    Int64,

    /// <summary>Invariant decimal string.</summary>
    [JsonStringEnumMemberName("uint64")]
    UInt64,

    /// <summary>Exact decimal as an invariant decimal string.</summary>
    Decimal,

    /// <summary>ISO 8601 UTC string preserving fractional precision.</summary>
    Timestamp,

    /// <summary>Schema-validated JSON array.</summary>
    Array,

    /// <summary>Schema-validated JSON object.</summary>
    Object,
}
