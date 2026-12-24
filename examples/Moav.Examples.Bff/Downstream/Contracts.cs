using System.Text.Json;

namespace Moav.Examples.Bff.Downstream;

// The application's own downstream contracts. A frontend of this BFF needs nothing from Moav: no SDK handle, gateway
// contract or storage detail appears here.

/// <summary>How far the application trusts one reading.</summary>
public enum ReadingQuality
{
    Good,

    /// <summary>A repeated or late occurrence.</summary>
    Suspect,

    /// <summary>The last value is older than the measurement allows.</summary>
    Stale,
    Invalid,

    /// <summary>The source explicitly reported no value.</summary>
    NoValue,

    /// <summary>The source left the value out.</summary>
    Missing,
}

/// <summary>Whether the data behind this application is current.</summary>
public enum UpstreamState
{
    Live,

    /// <summary>The connection was lost after it had worked: what was delivered is old.</summary>
    Stale,

    /// <summary>Never connected.</summary>
    Disconnected,
    Incompatible,

    /// <summary>A consumer read too slowly and items were lost.</summary>
    Gap,

    /// <summary>The selection is no longer offered. The stream ends.</summary>
    Ended,
}

/// <summary>What the locally collected records are known to cover.</summary>
public enum CollectionCoverage
{
    /// <summary>Collection has not started.</summary>
    Pending,

    /// <summary>No known gap since collection started.</summary>
    Complete,
    Incomplete,

    /// <summary>The upstream offers no recorded history to collect.</summary>
    Unavailable,
}

/// <summary>One measurable thing a consumer can ask for. <paramref name="Stream"/> is opaque.</summary>
public sealed record StreamDto(string Stream, string Source, string? Subject, string? SubjectName, string Name, string? Unit, string Kind);

/// <summary>A transformed observation: the selected value in its original unit, with its source time.</summary>
public sealed record ReadingDto(
    string Stream,
    JsonElement? Value,
    string? Unit,
    DateTimeOffset? SourceTime,
    DateTimeOffset ReceivedTime,
    ReadingQuality Quality,
    bool OutsideExpectedRange);

/// <summary>Payload of the <c>readings</c> server-sent event.</summary>
public sealed record ReadingsDto(IReadOnlyList<ReadingDto> Readings);

/// <summary>Payload of the <c>upstream</c> server-sent event.</summary>
public sealed record UpstreamDto(UpstreamState State);

public sealed record GatewayStatusDto(string Gateway, UpstreamState State, DateTimeOffset? LastConnected);

/// <summary>A hole in the local records.</summary>
public sealed record CoverageGapDto(string Reason, DateTimeOffset From, DateTimeOffset? Until, DateTimeOffset DetectedAt);

public sealed record CollectionDto(string Gateway, CollectionCoverage Coverage, long RecordCount, IReadOnlyList<CoverageGapDto> Gaps);
