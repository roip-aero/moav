using System.Threading.Channels;
using Moav.Provider.Abstractions;

namespace Moav.Application.Ingestion;

/// <summary>Moves reports from a provider's <see cref="IReportSource"/> into the bounded ingestion channel.</summary>
public static class ReportPump
{
    /// <summary>
    /// Reads until cancellation or the source completes. Awaiting the bounded writer propagates backpressure to the
    /// provider, which slows production instead of losing reports.
    /// </summary>
    public static async Task RunAsync(IReportSource source, ChannelWriter<IncomingReport> writer, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(writer);
        await foreach (var report in source.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            await writer.WriteAsync(report, cancellationToken).ConfigureAwait(false);
        }
    }
}
