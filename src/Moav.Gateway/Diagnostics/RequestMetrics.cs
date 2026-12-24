using System.Diagnostics.Metrics;
using Moav.Application.Requests.Abstractions;
using Moav.Contracts.Requests;

namespace Moav.Gateway.Diagnostics;

/// <summary>
/// Meter <c>Moav.Gateway.Requests</c>: acceptance, rejection, duration, timeout and indeterminate outcomes. The only label is
/// a status, so cardinality stays bounded; identifiers, inputs and results are never recorded.
/// </summary>
internal sealed class RequestMetrics : IDisposable
{
    public const string MeterName = "Moav.Gateway.Requests";

    private const string StatusTag = "status";

    private readonly Meter meter;
    private readonly Counter<long> accepted;
    private readonly Counter<long> rejected;
    private readonly Counter<long> timedOut;
    private readonly Counter<long> indeterminate;
    private readonly Histogram<double> duration;

    public RequestMetrics(IMeterFactory meterFactory)
    {
        ArgumentNullException.ThrowIfNull(meterFactory);
        meter = meterFactory.Create(MeterName);
        accepted = meter.CreateCounter<long>("moav.gateway.requests.accepted", "{request}", "Requests durably accepted.");
        rejected = meter.CreateCounter<long>("moav.gateway.requests.rejected", "{request}", "Submissions rejected.");
        timedOut = meter.CreateCounter<long>("moav.gateway.requests.timed_out", "{request}", "Requests that passed their deadline.");
        indeterminate = meter.CreateCounter<long>(
            "moav.gateway.requests.indeterminate", "{request}", "Requests whose outcome cannot be established.");
        duration = meter.CreateHistogram<double>("moav.gateway.requests.duration", "s", "Time from acceptance to the terminal state.");
    }

    public void Committed(StoredRequest request, RequestEvent committed)
    {
        if (committed.Revision == 1)
        {
            accepted.Add(1);
        }

        var status = committed.Status;
        if (status is RequestStatus.Accepted or RequestStatus.Running or RequestStatus.CancellationRequested)
        {
            return;
        }

        duration.Record(
            Math.Max(0, (committed.Timestamp - request.Detail.AcceptedAt).TotalSeconds),
            new KeyValuePair<string, object?>(StatusTag, status.ToString()));
        if (status == RequestStatus.TimedOut)
        {
            timedOut.Add(1);
        }
        else if (status == RequestStatus.Indeterminate)
        {
            indeterminate.Add(1);
        }
    }

    public void Rejected(int statusCode) => rejected.Add(1, new KeyValuePair<string, object?>(StatusTag, statusCode));

    public void Dispose() => meter.Dispose();
}
