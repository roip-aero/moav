using Moav.Application.Requests.Abstractions;
using Moav.Application.Requests.Notifications;
using Moav.Contracts.Requests;
using Moav.Gateway.Diagnostics;

namespace Moav.Gateway.Runtime;

/// <summary>Receives every committed revision: counts it and offers it to subscribers. Never blocks or throws.</summary>
internal sealed partial class RequestPublisher(
    RequestNotificationBroker broker,
    RequestMetrics metrics,
    FailureLimiter limiter,
    ILogger<RequestPublisher> logger) : IRequestNotifications
{
    public void Committed(StoredRequest request, RequestEvent committed)
    {
        try
        {
            metrics.Committed(request, committed);
            var detail = request.Detail;
            broker.Publish(new RequestNotification(detail.RequestId, detail.OperationId, detail.CorrelationId, committed));
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            // The revision is committed; consumers reconcile through queries.
            if (limiter.Allow("request.notification:" + error.GetType().Name))
            {
                LogFailed(logger, error.GetType().Name);
            }
        }
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "Request notification failed ({Failure})")]
    private static partial void LogFailed(ILogger logger, string failure);
}
