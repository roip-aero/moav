using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Threading.Channels;
using Moav.Provider.Abstractions;

namespace Moav.Provider.Benchmark;

/// <summary>A produced report with its present and absent field counts.</summary>
internal readonly record struct Produced(IncomingReport Report, int Present, int Absent);

/// <summary>
/// One start-to-stop cycle: its session, schedule position and report buffer. Members other than <see cref="Due"/>,
/// <see cref="Elapsed"/> and <see cref="Build"/> are called under the provider's lock.
/// </summary>
[SuppressMessage("Design", "CA1001:Types that own disposable fields should be disposable",
    Justification = "The token source has no timer or wait handle; disposing it would race a later cancel.")]
internal sealed class BenchmarkRun
{
    private readonly TimeProvider time;
    private readonly BenchmarkWorkload workload;
    private readonly long multiplier;
    private readonly TimeSpan peak;
    private readonly long started;
    private readonly DateTimeOffset epoch;
    private readonly string sessionId;
    private readonly CancellationTokenSource stopping = new();
    private long written;
    private long delayed;
    private bool blocked;
    private TimeSpan blockedUntil;

    public BenchmarkRun(
        TimeProvider time, BenchmarkWorkload workload, BenchmarkProfile profile, int capacity, string sessionId)
    {
        this.time = time;
        this.workload = workload;
        this.sessionId = sessionId;
        (multiplier, peak) = profile == BenchmarkProfile.Peak
            ? (workload.PeakMultiplier, workload.PeakDuration)
            : (1L, TimeSpan.Zero);
        started = time.GetTimestamp();
        epoch = time.GetUtcNow();
        Buffer = Channel.CreateBounded<Produced>(new BoundedChannelOptions(capacity)
        {
            SingleReader = true,
            SingleWriter = true,
            FullMode = BoundedChannelFullMode.Wait,
        });
        Stopping = stopping.Token;
    }

    public Channel<Produced> Buffer { get; }

    public CancellationToken Stopping { get; }

    /// <summary>True after release: buffered reports are not delivered.</summary>
    public bool Abandoned { get; private set; }

    /// <summary>Time since the start.</summary>
    public TimeSpan Elapsed => time.GetElapsedTime(started);

    /// <summary>Reports the schedule has made due so far.</summary>
    public long Offered => DueBy(Elapsed);

    /// <summary>Delayed reports, including those still waiting.</summary>
    public long Delayed => delayed + Math.Max(0, (blocked ? Offered : DueBy(blockedUntil)) - written);

    /// <summary>Time since the start at which the <paramref name="index"/>-th report (from 0) is due.</summary>
    public TimeSpan Due(long index)
    {
        var (second, slot) = Math.DivRem(index, workload.Slots.Length);
        // Scheduled time runs faster than the clock during the peak.
        var scheduled = TimeSpan.FromSeconds(second) + workload.Slots[slot].Offset;
        var peakEnd = peak * multiplier;
        return scheduled <= peakEnd
            ? TimeSpan.FromTicks((scheduled.Ticks + multiplier - 1) / multiplier)
            : peak + (scheduled - peakEnd);
    }

    public Produced Build(long index)
    {
        var (second, slot) = Math.DivRem(index, workload.Slots.Length);
        var (_, report, occurrence) = workload.Slots[slot];
        var sequence = (second * report.RatePerSecond) + occurrence;
        return new Produced(
            new IncomingReport(
                BenchmarkWorkload.ProviderId,
                workload.EntityId,
                report.Id,
                1,
                report.Payloads[sequence % report.Payloads.Length],
                epoch + Due(index),
                sessionId,
                string.Create(CultureInfo.InvariantCulture, $"{report.Id}-{sequence + 1}")),
            report.Present,
            report.Absent);
    }

    /// <summary>Buffers the report due at <paramref name="due"/>. False when the buffer is full.</summary>
    public bool TryWrite(Produced produced, TimeSpan due)
    {
        if (!Buffer.Writer.TryWrite(produced))
        {
            blocked = true;
            return false;
        }

        written++;
        if (due <= blockedUntil)
        {
            delayed++;
        }

        return true;
    }

    /// <summary>Everything due by now was held back by the full buffer.</summary>
    public void Unblock()
    {
        blocked = false;
        blockedUntil = Elapsed;
    }

    /// <summary>Ends production.</summary>
    public void Stop(bool abandon)
    {
        Abandoned = abandon;
        stopping.Cancel();
        Buffer.Writer.TryComplete();
    }

    private long DueBy(TimeSpan elapsed)
    {
        var scheduled = elapsed <= peak ? elapsed * multiplier : (peak * multiplier) + (elapsed - peak);
        var (second, rest) = Math.DivRem(scheduled.Ticks, TimeSpan.TicksPerSecond);
        // Binary search for the number of slots due within the last, partial second.
        int low = 0, high = workload.Slots.Length;
        while (low < high)
        {
            var middle = (low + high) / 2;
            if (workload.Slots[middle].Offset.Ticks <= rest)
            {
                low = middle + 1;
            }
            else
            {
                high = middle;
            }
        }

        return (second * workload.Slots.Length) + low;
    }
}
