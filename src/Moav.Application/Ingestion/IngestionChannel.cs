using System.Threading.Channels;
namespace Moav.Application.Ingestion;

/// <summary>
/// Bounded provider-to-processor channel with one reader. A full channel makes cooperative producers wait (backpressure);
/// nothing is discarded here. Items carry their admission receipt time.
/// </summary>
public sealed class IngestionChannel
{
    private readonly Channel<AdmittedReport> channel;

    /// <summary>Creates a channel with the configured capacity.</summary>
    public IngestionChannel(IngestionOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        Capacity = options.ChannelCapacity;
        channel = Channel.CreateBounded<AdmittedReport>(new BoundedChannelOptions(Capacity)
        {
            FullMode = BoundedChannelFullMode.Wait,
            SingleReader = true,
            SingleWriter = false,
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
