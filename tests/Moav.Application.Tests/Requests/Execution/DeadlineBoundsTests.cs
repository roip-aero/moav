using Moav.Application.Requests.Execution;
using Moav.Contracts.Catalog;

namespace Moav.Application.Tests.Requests.Execution;

public sealed class DeadlineBoundsTests
{
    private static readonly DateTimeOffset Accepted = DateTimeOffset.UnixEpoch;

    [Theory]
    [InlineData(false, null, 30_000)]
    [InlineData(false, 1, 1)]
    [InlineData(false, 120_000, 120_000)]
    [InlineData(true, null, 2_000)]
    [InlineData(true, 1_000, 1_000)]
    [InlineData(true, 3_000, 3_000)]
    public void The_deadline_is_the_requested_or_default_timeout(bool bounded, int? requested, int expectedMs)
    {
        var bounds = bounded ? new OperationTimeout(1_000, 2_000, 3_000) : null;

        Assert.Equal(Accepted.AddMilliseconds(expectedMs), RequestDeadlines.Resolve(Accepted, bounds, requested));
    }

    [Theory]
    [InlineData(false, 0)]
    [InlineData(false, 120_001)]
    [InlineData(true, 999)]
    [InlineData(true, 3_001)]
    public void A_timeout_outside_the_bounds_is_refused(bool bounded, int requested)
    {
        var bounds = bounded ? new OperationTimeout(1_000, 2_000, 3_000) : null;

        Assert.Throws<ArgumentOutOfRangeException>(() => RequestDeadlines.Resolve(Accepted, bounds, requested));
    }

    [Theory]
    [InlineData(0, 1, 1)]
    [InlineData(1, 0, 1)]
    [InlineData(1, 1, 0)]
    public void Ceilings_below_one_are_refused(int workers, int pending, int outputBytes)
    {
        var options = new RequestExecutionOptions { Workers = workers, MaximumPending = pending, MaximumOutputBytes = outputBytes };

        Assert.Throws<ArgumentOutOfRangeException>(options.Validate);
    }
}
