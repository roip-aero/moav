using Moav.Contracts.Quality;
using Moav.Contracts.Subscriptions;

namespace Moav.Load;

/// <summary>What a subscription handle itself disclosed as lost.</summary>
internal sealed record Disclosure(long LostObservations, long DroppedBatches, long Discontinuities);

/// <summary>
/// The per-stream account of one subscription, fed only by what the consumer read. It holds no SDK handle, so the loss rules
/// are checked deterministically by <see cref="SelfCheck"/>. Not thread safe: the owner serializes access.
/// </summary>
internal sealed class StreamTracking(DeliveryMode mode, IReadOnlyDictionary<string, double> intervalSeconds, Schedule schedule)
{
    /// <summary>
    /// How much later than its signal interval a stream may be before it counts as silent. With the 3 s slow signals the
    /// longest limit is 4.5 s, which every measured phase must exceed.
    /// </summary>
    public const double StallMarginSeconds = 1.5;

    private readonly Dictionary<string, StreamState> streams =
        intervalSeconds.ToDictionary(s => s.Key, s => new StreamState(s.Value), StringComparer.Ordinal);

    private long batchSequence;
    private long skippedBatches;
    private int largestBatch;

    public DeliveryMode Mode { get; } = mode;

    public long Batches { get; private set; }

    public long Observations { get; private set; }

    public long Present { get; private set; }

    public long Absent { get; private set; }

    public long Missing { get; private set; }

    public long OutOfOrder { get; private set; }

    public void Consume(SignalBatch batch, DateTimeOffset now, Latencies? latency)
    {
        Batches++;
        if (batchSequence > 0)
        {
            skippedBatches += Math.Max(0, batch.BatchSequence - batchSequence - 1);
        }

        batchSequence = batch.BatchSequence;
        largestBatch = Math.Max(largestBatch, batch.Observations.Count);
        foreach (var observation in batch.Observations)
        {
            Observations++;
            latency?.Add((now - observation.ReceivedTimestamp).TotalMilliseconds);
            if (!streams.TryGetValue(observation.SignalId, out var state))
            {
                continue;
            }

            state.ReceivedAt = now;
            if (observation.IngestionSequence <= state.Sequence)
            {
                OutOfOrder++;
            }

            state.Sequence = observation.IngestionSequence;
            if (observation.Availability != Availability.Present)
            {
                Absent++;
                continue;
            }

            Present++;
            var scheduled = schedule.Seconds(observation.SourceTimestamp!.Value);
            // Latest coalesces on purpose; the other modes owe every present value, since successive values differ.
            if (Mode != DeliveryMode.Latest && state.Scheduled is { } previous)
            {
                Missing += Math.Max(0, (long)Math.Round((scheduled - previous) / state.IntervalSeconds) - 1);
            }

            state.Scheduled = scheduled;
        }
    }

    /// <summary>Streams that never delivered, or have been quiet longer than their interval allows.</summary>
    public int Silent(DateTimeOffset now) => streams.Values.Count(s =>
        s.ReceivedAt is not { } received || (now - received).TotalSeconds > s.IntervalSeconds + StallMarginSeconds);

    /// <summary>
    /// Missing values beyond what was disclosed: the gateway's lost count, plus the dropped or skipped batches at the size of
    /// the largest batch this subscription delivered.
    /// </summary>
    public long Unexplained(Disclosure disclosed)
    {
        var batches = Math.Max(disclosed.DroppedBatches, disclosed.Discontinuities > 0 ? skippedBatches : 0);
        return Math.Max(0, Missing - disclosed.LostObservations - (batches * largestBatch));
    }

    private sealed class StreamState(double intervalSeconds)
    {
        public double IntervalSeconds { get; } = intervalSeconds;

        public double? Scheduled { get; set; }

        public long Sequence { get; set; }

        /// <summary>Null until the stream delivers something.</summary>
        public DateTimeOffset? ReceivedAt { get; set; }
    }
}
