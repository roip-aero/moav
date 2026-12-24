using Moav.Contracts.Requests;
using Moav.Domain.Requests;

namespace Moav.Domain.Tests.Requests;

public sealed class RequestLifecycleTests
{
    private const RequestStatus Accepted = RequestStatus.Accepted;
    private const RequestStatus Running = RequestStatus.Running;
    private const RequestStatus Cancelling = RequestStatus.CancellationRequested;
    private const RequestStatus Succeeded = RequestStatus.Succeeded;
    private const RequestStatus Failed = RequestStatus.Failed;
    private const RequestStatus Cancelled = RequestStatus.Cancelled;
    private const RequestStatus TimedOut = RequestStatus.TimedOut;
    private const RequestStatus Indeterminate = RequestStatus.Indeterminate;

    // The transition table of requests.md, written out independently of the implementation.
    private static readonly HashSet<(RequestStatus From, RequestStatus To)> Allowed =
    [
        (Accepted, Running), (Accepted, Cancelled), (Accepted, TimedOut), (Accepted, Failed),
        (Running, Succeeded), (Running, Failed), (Running, TimedOut), (Running, Cancelling), (Running, Indeterminate),
        (Cancelling, Cancelled), (Cancelling, Succeeded), (Cancelling, Failed), (Cancelling, TimedOut), (Cancelling, Indeterminate),
    ];

    public static TheoryData<RequestStatus, RequestStatus> Pairs()
    {
        var data = new TheoryData<RequestStatus, RequestStatus>();
        foreach (var from in Enum.GetValues<RequestStatus>())
        {
            foreach (var to in Enum.GetValues<RequestStatus>())
            {
                data.Add(from, to);
            }
        }

        return data;
    }

    [Theory]
    [MemberData(nameof(Pairs))]
    public void Every_state_pair_is_allowed_or_forbidden(RequestStatus from, RequestStatus to) =>
        Assert.Equal(Allowed.Contains((from, to)), RequestLifecycle.CanTransition(from, to));

    [Theory]
    [InlineData(Accepted, false, false)]
    [InlineData(Running, false, true)]
    [InlineData(Cancelling, false, true)]
    [InlineData(Succeeded, true, false)]
    [InlineData(Failed, true, false)]
    [InlineData(Cancelled, true, false)]
    [InlineData(TimedOut, true, false)]
    [InlineData(Indeterminate, true, false)]
    public void Terminal_states_are_immutable(RequestStatus status, bool terminal, bool progress)
    {
        Assert.Equal(terminal, RequestLifecycle.IsTerminal(status));
        Assert.Equal(progress, RequestLifecycle.AcceptsProgress(status));
        if (terminal)
        {
            Assert.All(Enum.GetValues<RequestStatus>(), to => Assert.False(RequestLifecycle.CanTransition(status, to)));
        }
    }

    [Fact]
    public void The_table_covers_every_declared_state()
    {
        Assert.Equal(8, Enum.GetValues<RequestStatus>().Length);
        Assert.False(RequestLifecycle.CanTransition((RequestStatus)99, Running));
        Assert.False(RequestLifecycle.CanTransition(Accepted, (RequestStatus)99));
    }
}
