using System.Threading.Channels;
using Moav.Application.History.Recording;
using Moav.Provider.Abstractions;

namespace Moav.Application.Ingestion;

/// <summary>Moves reports from a provider's <see cref="IReportSource"/> into the bounded ingestion channel.</summary>
public static class ReportPump
{
    /// <summary>
    /// Reads until cancellation or the source completes. Each report is stamped with its receipt time from
    /// <paramref name="time"/> when it is taken from the source, before awaiting channel room. Awaiting the bounded
    /// writer propagates backpressure to the provider, which slows production instead of losing reports.
    /// An optional trusted controller resolves (origin, source session) to its confirmed generation.
    /// Return null for unconfirmed sessions. Never infer a restart from a change of ID alone.
    /// </summary>
    public static async Task RunAsync(IReportSource source, ChannelWriter<AdmittedReport> writer, TimeProvider time,
        CancellationToken cancellationToken, Func<string, string, long?>? confirmedGeneration = null, HistoryRecorder? recorder = null)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(writer);
        ArgumentNullException.ThrowIfNull(time);
        await foreach (var report in source.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            var admitted = new AdmittedReport(report, recorder?.Admit() ?? time.GetUtcNow())
            {
                SyntheticSessionGeneration = report.SourceSessionId is { Length: > 0 } session
                    ? confirmedGeneration?.Invoke(report.ProviderId, session)
                    : null,
            };
            var write = writer.WriteAsync(admitted, cancellationToken);
            if (!write.IsCompleted)
            {
                QueueMetrics.ProducerWaits.Add(1);
            }

            await write.ConfigureAwait(false);
        }
    }
}
