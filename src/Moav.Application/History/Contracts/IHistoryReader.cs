using Moav.Application.History.Models;
using Moav.Contracts.Identity;
using Moav.Contracts.Observations;

namespace Moav.Application.History.Contracts;

public interface IHistoryReader
{
    Task<RawPage<StreamKey, SignalObservation>> QuerySignalsAsync(RawQuery<StreamKey> query, CancellationToken cancellationToken);
    Task<RawPage<ReportStreamKey, ReportObservation>> QueryReportsAsync(RawQuery<ReportStreamKey> query, CancellationToken cancellationToken);
}
