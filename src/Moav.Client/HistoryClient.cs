using Moav.Client.Internal;
using Moav.Contracts.History;
using Moav.Contracts.Observations;

namespace Moav.Client;

public partial interface ICommunicationClient
{
    Task<HistoryResult<SignalKey, SignalObservation>> QuerySignalHistoryAsync(HistoryQuery<SignalKey> query, CancellationToken cancellationToken = default);

    Task<HistoryResult<ReportKey, ReportObservation>> QueryReportHistoryAsync(HistoryQuery<ReportKey> query, CancellationToken cancellationToken = default);

    Task<RecoveryResult> QueryRecoveryAsync(RecoveryQuery query, CancellationToken cancellationToken = default);

    Task<HistoryAvailability> GetHistoryAvailabilityAsync(string? from = null, string? until = null, CancellationToken cancellationToken = default);

    Task<HistoryParent> GetHistoryParentAsync(string observationRef, CancellationToken cancellationToken = default);

    Task ExportHistoryAsync(ExportRequest request, Stream destination, CancellationToken cancellationToken = default);
}

public sealed partial class CommunicationClient
{
    private readonly SemaphoreSlim historyReaders = new(4, 4);

    private Task<T> HistoryAsync<T>(Func<CancellationToken, Task<T>> read, CancellationToken cancellationToken) =>
        RestAsync(async token =>
        {
            await historyReaders.WaitAsync(token).ConfigureAwait(false);
            try
            {
                return await read(token).ConfigureAwait(false);
            }
            finally
            {
                historyReaders.Release();
            }
        }, cancellationToken);

    public Task<HistoryResult<SignalKey, SignalObservation>> QuerySignalHistoryAsync(HistoryQuery<SignalKey> query, CancellationToken cancellationToken = default) =>
        HistoryAsync(token => rest.PostIdempotentAsync<HistoryQuery<SignalKey>, HistoryResult<SignalKey, SignalObservation>>("history/signals/query", query, token), cancellationToken);

    public Task<HistoryResult<ReportKey, ReportObservation>> QueryReportHistoryAsync(HistoryQuery<ReportKey> query, CancellationToken cancellationToken = default) =>
        HistoryAsync(token => rest.PostIdempotentAsync<HistoryQuery<ReportKey>, HistoryResult<ReportKey, ReportObservation>>("history/reports/query", query, token), cancellationToken);

    public Task<RecoveryResult> QueryRecoveryAsync(RecoveryQuery query, CancellationToken cancellationToken = default) =>
        HistoryAsync(token => rest.PostIdempotentAsync<RecoveryQuery, RecoveryResult>("history/recovery/query", query, token), cancellationToken);

    public Task<HistoryAvailability> GetHistoryAvailabilityAsync(string? from = null, string? until = null, CancellationToken cancellationToken = default) =>
        HistoryAsync(token => rest.GetAsync<HistoryAvailability>(RestTransport.Query("history/availability", ("from", from), ("to", until)), token), cancellationToken);

    public Task<HistoryParent> GetHistoryParentAsync(string observationRef, CancellationToken cancellationToken = default) =>
        HistoryAsync(token => rest.GetAsync<HistoryParent>("history/reports/" + Uri.EscapeDataString(observationRef), token), cancellationToken);

    public Task ExportHistoryAsync(ExportRequest request, Stream destination, CancellationToken cancellationToken = default) =>
        HistoryAsync(token => rest.ExportAsync(request, destination, token), cancellationToken);
}
