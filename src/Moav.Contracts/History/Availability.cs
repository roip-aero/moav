using System.Text.Json.Serialization;

namespace Moav.Contracts.History;

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record HistoryPosition(string Lineage, string Token);
public sealed record ReceiptRange(DateTimeOffset From, DateTimeOffset To);
public sealed record HistoryGap(ReceiptRange Interval, string Reason, bool Uncertain, string? LostCount, string? ProviderId);
public enum Continuity { Unknown, Partial, Complete }

/// <summary>Recorder-wide receipt-time coverage. Available describes retained receipts, independent of continuity.</summary>
public sealed record HistoryAvailability(HistoryPosition CommittedPosition, double RecordingLagMs, bool Degraded,
    ReceiptRange? Available, ReceiptCoverage ReceiptCoverage);

public sealed record ReceiptCoverage(ReceiptRange Requested, Continuity Status,
    IReadOnlyList<HistoryGap> Gaps, IReadOnlyList<ReceiptRange> Covered);
