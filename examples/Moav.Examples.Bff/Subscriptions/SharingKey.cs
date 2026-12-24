using System.Text.Json;
using Moav.Client;
using Moav.Contracts.History;
using Moav.Contracts.Identity;
using Moav.Contracts.Subscriptions;

namespace Moav.Examples.Bff.Subscriptions;

internal enum StreamKind
{
    Signals,
    Reports,
}

/// <summary>
/// Everything that must be equal for two consumers to share one upstream subscription. <c>Streams</c> is the canonical
/// selection (provider, entity, ID), encoded so that no two selections collide.
/// </summary>
internal sealed record SharingKey(
    StreamKind Kind,
    string Streams,
    DeliveryMode Delivery,
    int? IntervalMs,
    QualityPolicy Quality,
    bool IncludeSnapshot,
    RecoveryMode Recovery,
    TimeSpan? RecoveryDuration,
    int RecoveryBufferCapacity,
    HistoryPosition? Checkpoint)
{
    /// <summary>Distinct streams in ordinal order.</summary>
    public static StreamKey[] Canonicalize(IEnumerable<StreamKey> streams) =>
        [.. streams.Distinct()
            .OrderBy(s => s.ProviderId, StringComparer.Ordinal)
            .ThenBy(s => s.EntityId, StringComparer.Ordinal)
            .ThenBy(s => s.Id, StringComparer.Ordinal)];

    public static SharingKey Create(
        StreamKind kind,
        StreamKey[] canonical,
        DeliveryMode delivery,
        int? intervalMs,
        QualityPolicy quality,
        bool includeSnapshot,
        RecoveryOptions recovery) =>
        new(
            kind,
            JsonSerializer.Serialize(canonical),
            delivery,
            intervalMs,
            quality,
            includeSnapshot,
            recovery.Mode,
            recovery.Duration,
            recovery.BufferCapacity,
            recovery.Checkpoint);
}
