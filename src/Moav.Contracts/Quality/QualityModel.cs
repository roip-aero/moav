namespace Moav.Contracts.Quality;

/// <summary>Whether an observation conformed to its schema (contracts.md "Quality and restoration").</summary>
public enum Validity
{
    /// <summary>Validity has not been established.</summary>
    Unknown = 0,

    /// <summary>Conforms to the report schema.</summary>
    Valid,

    /// <summary>Violates the report schema. Invalid reports never update state or normal history.</summary>
    Invalid,
}

/// <summary>Presence of a measurement in the latest eligible report.</summary>
public enum Availability
{
    /// <summary>A value is present.</summary>
    Present = 0,

    /// <summary>The source sent an explicit, schema-permitted JSON null.</summary>
    Null,

    /// <summary>The optional property was missing. Distinct from zero, false and null.</summary>
    Absent,
}

/// <summary>Freshness computed from elapsed receipt time and the descriptor threshold.</summary>
public enum Freshness
{
    /// <summary>Observed, but the descriptor declares no staleness threshold.</summary>
    Unknown = 0,

    /// <summary>Within the staleness threshold.</summary>
    Fresh,

    /// <summary>Older than the staleness threshold.</summary>
    Stale,

    /// <summary>No eligible measurement has been received.</summary>
    NeverReceived,
}

/// <summary>Independent quality flags. Serialized as an array of camelCase names.</summary>
[Flags]
[global::System.Diagnostics.CodeAnalysis.SuppressMessage("Naming", "CA1711:Identifiers should not have incorrect suffix", Justification = "'Flags' is the specification term for these quality markers.")]
public enum ObservationFlags
{
    /// <summary>No flags.</summary>
    None = 0,

    /// <summary>Repeat of an already admitted source observation identity. Cannot refresh current state.</summary>
    Duplicate = 1,

    /// <summary>Effective time earlier than the newest eligible observation of the stream.</summary>
    OutOfOrder = 2,

    /// <summary>Valid value outside the descriptor's expected range.</summary>
    OutsideExpectedRange = 4,

    /// <summary>No source time was supplied; effective time falls back to receipt time.</summary>
    SourceTimeUnavailable = 8,
}
