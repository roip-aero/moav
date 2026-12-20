using System.Threading.Channels;
using Moav.Provider.Abstractions;

namespace Moav.Application.Ingestion;

/// <summary>
/// Bounded provider-to-processor channel with one reader. A full channel makes cooperative producers wait (backpressure);
/// nothing is discarded here.
/// </summary>
public sealed class IngestionChannel
{
    private readonly Channel<IncomingReport> channel;

    /// <summary>Creates a channel with the configured capacity.</summary>
    public IngestionChannel(IngestionOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        Capacity = options.ChannelCapacity;
        channel = Channel.CreateBounded<IncomingReport>(new BoundedChannelOptions(Capacity)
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
    public ChannelWriter<IncomingReport> Writer => channel.Writer;

    /// <summary>Reader used by the single ordered processor.</summary>
    public ChannelReader<IncomingReport> Reader => channel.Reader;
}
