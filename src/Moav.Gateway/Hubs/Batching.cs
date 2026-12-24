using System.Text;
using System.Text.Json;
using Moav.Contracts.Observations;
using Moav.Contracts.Serialization;

namespace Moav.Gateway.Hubs;

/// <summary>One planned <see cref="Moav.Contracts.Subscriptions.SignalBatch"/>.</summary>
/// <param name="BatchSequence">Sequence the batch is sent with.</param>
/// <param name="Observations">Observations in order.</param>
/// <param name="SerializedBytes">Exact serialized size of the whole batch, envelope included.</param>
internal sealed record PlannedBatch<T>(long BatchSequence, IReadOnlyList<T> Observations, int SerializedBytes);

/// <summary>Batches to send, and the observation that could not be sent at all (with everything after it), if any.</summary>
/// <param name="Batches">Batches to send in order.</param>
/// <param name="Undeliverable">Observations from the first oversized one onward; empty when everything fits.</param>
internal sealed record BatchPlan<T>(IReadOnlyList<PlannedBatch<T>> Batches, IReadOnlyList<T> Undeliverable);

/// <summary>
/// Plans <c>SignalBatch</c> and <c>ReportBatch</c> payloads from drained observations (api.md delivery limits): at most 500 items and at most
/// 256 KiB serialized, measured exactly with the real envelope (session, subscription ID, sequences) on the wire contract.
/// </summary>
/// <remarks>
/// An observation that does not fit an otherwise empty batch is the bounded single-item exception: it is sent alone when
/// its value fits <c>MaxReportBytes</c> plus <see cref="ObservationEnvelopeAllowance"/> for observation metadata.
/// Reports are admitted by raw UTF-8 size. JSON escaping can expand each payload byte to at most six bytes (e.g. a
/// less-than sign). Only the measured escaped payload gets this exception. The batch envelope is measured separately.
/// Failure makes this and every later drained observation undeliverable and the caller reports a delivery gap.
/// </remarks>
internal static class BatchPlanner
{
    /// <summary>Maximum observations per batch.</summary>
    public const int MaxItems = 500;

    /// <summary>Maximum serialized size of one batch.</summary>
    public const int MaxBytes = 256 * 1024;

    /// <summary>Allowance for one observation's metadata (identifiers, timestamps, flags) around its value.</summary>
    public const int ObservationEnvelopeAllowance = 4 * 1024;

    /// <summary>Plans batches for <paramref name="observations"/>, numbering them from <paramref name="nextSequence"/>.</summary>
    /// <param name="observations">Drained observations in order.</param>
    /// <param name="nextSequence">Sequence of the first planned batch.</param>
    /// <param name="envelopeBytes">Serialized size of a batch with this sequence and no observations.</param>
    /// <param name="maxReportBytes">The ingestion payload limit that bounds the single-item exception.</param>
    /// <param name="measure">Serialized size of one observation; defaults to the wire contract.</param>
    /// <param name="maxItems">Item limit.</param>
    /// <param name="maxBytes">Size limit.</param>
    public static BatchPlan<T> Plan<T>(
        IReadOnlyList<T> observations,
        long nextSequence,
        Func<long, int> envelopeBytes,
        int maxReportBytes,
        Func<T, int>? measure = null,
        int maxItems = MaxItems,
        int maxBytes = MaxBytes)
    {
        ArgumentNullException.ThrowIfNull(observations);
        ArgumentNullException.ThrowIfNull(envelopeBytes);
        measure ??= SerializedSize;
        var singleItemLimit = (long)maxReportBytes + ObservationEnvelopeAllowance;
        var batches = new List<PlannedBatch<T>>();
        var current = new List<T>();
        var sequence = nextSequence;
        var size = envelopeBytes(sequence);

        void Flush()
        {
            batches.Add(new PlannedBatch<T>(sequence, current, size));
            current = [];
            sequence++;
            size = envelopeBytes(sequence);
        }

        for (var i = 0; i < observations.Count; i++)
        {
            var observation = observations[i];
            var item = measure(observation);
            if (current.Count > 0 && (current.Count >= maxItems || size + 1 + item > maxBytes))
            {
                Flush();
            }

            if (current.Count == 0 && size + item > maxBytes)
            {
                // Bounded single-item exception: alone, or not at all.
                var fits = observation is ReportObservation report
                    ? Encoding.UTF8.GetByteCount(report.Data.GetRawText()) <= maxReportBytes &&
                        item - SerializedSize(report.Data) <= ObservationEnvelopeAllowance
                    : item <= singleItemLimit;
                if (!fits)
                {
                    return new BatchPlan<T>(batches, [.. observations.Skip(i)]);
                }

                current.Add(observation);
                size += item;
                Flush();
                continue;
            }

            size += current.Count == 0 ? item : 1 + item; // array separator after the first item
            current.Add(observation);
        }

        if (current.Count > 0)
        {
            Flush();
        }

        return new BatchPlan<T>(batches, []);
    }

    /// <summary>Serialized size of one observation on the wire contract.</summary>
    public static int SerializedSize<T>(T observation) => JsonSerializer.SerializeToUtf8Bytes(observation, MoavJson.Options).Length;
}

/// <summary>
/// The delivery delay, counted from when the oldest pending observation became pending: at most 50 ms of batching, or
/// one coalescing interval in Latest mode (from the first of a stream's coalesced observations).
/// </summary>
internal static class BatchTiming
{
    /// <summary>Remaining delay; zero when nothing is pending, the deadline has passed or a full non-Latest batch is waiting.</summary>
    public static TimeSpan DelayFor(DateTimeOffset? oldestPendingSince, int pendingCount, DateTimeOffset now, TimeSpan maxDelay, bool latest = false)
    {
        if (oldestPendingSince is not { } oldest || (!latest && pendingCount >= BatchPlanner.MaxItems))
        {
            return TimeSpan.Zero;
        }

        var remaining = oldest + maxDelay - now;
        return remaining > TimeSpan.Zero ? remaining : TimeSpan.Zero;
    }
}
