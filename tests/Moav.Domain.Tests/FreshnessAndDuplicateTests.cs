using Moav.Contracts.Quality;
using Moav.Domain.Identity;
using Moav.Domain.State;

namespace Moav.Domain.Tests;

public class FreshnessPolicyTests
{
    private static readonly DateTimeOffset T0 = new(2026, 1, 1, 10, 0, 0, TimeSpan.Zero);

    [Fact]
    public void Never_received_without_observation() => Assert.Equal(Freshness.NeverReceived, FreshnessPolicy.Evaluate(null, 5000, T0));

    [Fact]
    public void Unknown_without_threshold_once_observed() => Assert.Equal(Freshness.Unknown, FreshnessPolicy.Evaluate(T0, null, T0.AddHours(1)));

    [Theory]
    [InlineData(0, Freshness.Fresh)]
    [InlineData(5000, Freshness.Fresh)]
    [InlineData(5001, Freshness.Stale)]
    public void Stale_strictly_after_threshold(int elapsedMs, Freshness expected) =>
        Assert.Equal(expected, FreshnessPolicy.Evaluate(T0, 5000, T0.AddMilliseconds(elapsedMs)));
}

public class DuplicateWindowTests
{
    private static ObservationIdentity Id(string observationId, string? session = "run-1") => new("example.source", session, "unit-1", "example.report", observationId);

    [Fact]
    public void Repeated_identity_with_same_content_is_duplicate()
    {
        var window = new DuplicateWindow(10);
        Assert.Equal(DuplicateCheck.New, window.Check(Id("o1"), "h1"));
        Assert.Equal(DuplicateCheck.Duplicate, window.Check(Id("o1"), "h1"));
    }

    [Fact]
    public void Repeated_identity_with_changed_content_is_a_conflict()
    {
        var window = new DuplicateWindow(10);
        window.Check(Id("o1"), "h1");
        Assert.Equal(DuplicateCheck.Conflict, window.Check(Id("o1"), "h2"));
    }

    [Fact]
    public void Identical_content_under_different_identities_is_not_a_duplicate()
    {
        var window = new DuplicateWindow(10);
        window.Check(Id("o1"), "same");
        Assert.Equal(DuplicateCheck.New, window.Check(Id("o2"), "same"));
        Assert.Equal(DuplicateCheck.New, window.Check(Id("o1", "run-2"), "same"));
        Assert.Equal(DuplicateCheck.New, window.Check(Id("o1") with { ProviderId = "other" }, "same"));
        Assert.Equal(DuplicateCheck.New, window.Check(Id("o1") with { EntityId = null }, "same"));
        Assert.Equal(DuplicateCheck.New, window.Check(Id("o1") with { ReportId = "other" }, "same"));
    }

    [Fact]
    public void Window_is_bounded_and_counts_evictions()
    {
        var window = new DuplicateWindow(2);
        window.Check(Id("o1"), "h");
        window.Check(Id("o2"), "h");
        Assert.Equal(DuplicateCheck.Duplicate, window.Check(Id("o1"), "h"));
        window.Check(Id("o3"), "h");
        Assert.Equal(2, window.Count);
        Assert.Equal(1, window.Evicted);
        Assert.Equal(DuplicateCheck.New, window.Check(Id("o1"), "h"));
    }
}
