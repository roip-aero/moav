using System.Collections.Immutable;

namespace Moav.Application.History.Models;

public enum ParentStatus { Unknown, Pending, Committed, Expired }
public sealed record ParentResult(ParentStatus Status, CommittedOccurrence? Item = null);

public sealed record ReceiptInterval
{
    public ReceiptInterval(DateTimeOffset from, DateTimeOffset to)
    {
        if (from.Offset != TimeSpan.Zero || to.Offset != TimeSpan.Zero || from >= to)
        {
            throw new ArgumentException("Expected a nonempty UTC receipt interval.", nameof(from));
        }
        From = from;
        To = to;
    }

    public DateTimeOffset From { get; }
    public DateTimeOffset To { get; }
}

public enum RecorderEvent { Started, Checkpoint, Stopped }
public sealed record RecorderMarker(string GatewaySessionId, RecorderEvent Event, DateTimeOffset ReceiptTime);
public sealed record RecordingGap(ReceiptInterval Interval, string Reason, bool Uncertain, long? LostCount = null, string? ProviderId = null);
public enum CoverageStatus { Unknown, Partial, Complete }

/// <summary>Recorder-wide continuity. Available is the extent of retained receipt times, independent of continuity.</summary>
public sealed record HistoryCoverage(ReceiptInterval Requested, CoverageStatus Status, StoragePosition Boundary,
    ReceiptInterval? Available, ImmutableArray<RecordingGap> Gaps, ImmutableArray<ReceiptInterval> Covered);

/// <summary>Delete at most Limit oldest reports strictly before ReceivedBefore, including all child signals.</summary>
public sealed record RetentionRequest(DateTimeOffset ReceivedBefore, int Limit = 10_000, bool UnderPressure = false);
public sealed record StorageAccounting(long DatabaseBytes, long WalBytes, long ReusableBytes);
public sealed record RetentionResult(int Removed, bool HasMore, ReceiptInterval? Available, StorageAccounting Accounting);
