using System.Threading.Channels;
using Moav.Application.History.Recording;

namespace Moav.Application.Ingestion;

/// <summary>
/// Bounded provider-to-processor channel with one reader. A full channel makes cooperative producers wait (backpressure);
/// uncontrollable inputs instead evict the oldest item. Items carry their admission receipt time.
/// </summary>
public sealed class IngestionChannel
{
    private readonly Channel<AdmittedReport> channel;

    private long lost;
    public long Lost => Interlocked.Read(ref lost);

    public static IngestionChannel Uncontrollable(IngestionOptions options, HistoryRecorder? recorder = null) =>
        new(options, true, recorder);

    /// <summary>Creates a channel with the configured capacity.</summary>
    public IngestionChannel(IngestionOptions options) : this(options, false, null) { }

    private IngestionChannel(IngestionOptions options, bool drop, HistoryRecorder? recorder)
    {
        ArgumentNullException.ThrowIfNull(options);
        Capacity = options.ChannelCapacity;
        channel = Channel.CreateBounded<AdmittedReport>(new BoundedChannelOptions(Capacity)
        {
            FullMode = drop ? BoundedChannelFullMode.DropOldest : BoundedChannelFullMode.Wait,
            SingleReader = true,
            SingleWriter = false,
        }, item =>
        {
            Interlocked.Increment(ref lost);
            QueueMetrics.Lost.Add(1);
            recorder?.RecordIngestionLoss(item.ReceivedAt);
        });
    }

    /// <summary>Configured capacity.</summary>
    public int Capacity { get; }

    /// <summary>Reports currently queued.</summary>
    public int Depth => channel.Reader.Count;

    /// <summary>Writer used by provider pumps.</summary>
    public ChannelWriter<AdmittedReport> Writer => channel.Writer;

    /// <summary>Reader used by the single ordered processor.</summary>
    public ChannelReader<AdmittedReport> Reader => channel.Reader;
}
