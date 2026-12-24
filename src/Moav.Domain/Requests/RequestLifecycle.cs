using Moav.Contracts.Requests;

namespace Moav.Domain.Requests;

/// <summary>
/// The request state machine (requests.md "Transitions"). Competing transitions are serialized by revision: the first one
/// committed wins and a terminal state never changes.
/// </summary>
public static class RequestLifecycle
{
    /// <summary>True when <paramref name="status"/> is terminal and immutable.</summary>
    public static bool IsTerminal(RequestStatus status) => status is RequestStatus.Succeeded or RequestStatus.Failed
        or RequestStatus.Cancelled or RequestStatus.TimedOut or RequestStatus.Indeterminate;

    /// <summary>True when a request in <paramref name="from"/> may move to <paramref name="to"/>.</summary>
    public static bool CanTransition(RequestStatus from, RequestStatus to) => from switch
    {
        RequestStatus.Accepted => to is RequestStatus.Running or RequestStatus.Cancelled or RequestStatus.TimedOut
            or RequestStatus.Failed,
        RequestStatus.Running => to is RequestStatus.Succeeded or RequestStatus.Failed or RequestStatus.TimedOut
            or RequestStatus.CancellationRequested or RequestStatus.Indeterminate,
        RequestStatus.CancellationRequested => to is RequestStatus.Cancelled or RequestStatus.Succeeded
            or RequestStatus.Failed or RequestStatus.TimedOut or RequestStatus.Indeterminate,
        _ => false,
    };

    /// <summary>True when progress may be recorded without changing state.</summary>
    public static bool AcceptsProgress(RequestStatus status) =>
        status is RequestStatus.Running or RequestStatus.CancellationRequested;
}
