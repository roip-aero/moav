using System.Text.Json;
using Moav.Provider.Abstractions;

namespace Moav.Provider.SyntheticUavA.Tests;

/// <summary>Session identity is unique per start and kept apart from the deterministic content.</summary>
public sealed class SessionIdentityTests
{
    private const string AtEpoch = "^run-20260101T000000000Z-[0-9a-f]{8}$";

    [Fact]
    public async Task Providers_started_at_the_same_time_get_different_sessions_but_identical_content()
    {
        await using var first = await Harness.StartedAsync(seed: 11);
        await using var second = await Harness.StartedAsync(seed: 11);
        var firstSession = first.Provider.CurrentSessionId;
        var secondSession = second.Provider.CurrentSessionId;

        var a = await first.RunPeriodsAsync(20);
        var b = await second.RunPeriodsAsync(20);

        Assert.Matches(AtEpoch, firstSession);
        Assert.Matches(AtEpoch, secondSession);
        Assert.NotEqual(firstSession, secondSession);
        Assert.All(a, r => Assert.Equal(firstSession, r.SourceSessionId));
        Assert.All(b, r => Assert.Equal(secondSession, r.SourceSessionId));
        Assert.Equal(a.Select(Harness.Describe), b.Select(Harness.Describe));
    }

    [Fact]
    public async Task Session_id_carries_the_start_time_from_the_time_provider()
    {
        await using var harness = new Harness();
        await harness.Provider.InitializeAsync(Harness.Token);
        harness.Clock.Advance(TimeSpan.FromMilliseconds(61_234));

        await harness.Provider.StartAsync(Harness.Token);

        Assert.Matches("^run-20260101T000101234Z-[0-9a-f]{8}$", harness.Provider.CurrentSessionId);
    }

    [Fact]
    public async Task Every_restart_opens_a_new_session_even_at_the_same_instant()
    {
        await using var harness = await Harness.StartedAsync();
        var sessions = new List<string?>();

        // Time never advances: only the random suffix can tell these sessions apart.
        for (var i = 0; i < 50; i++)
        {
            sessions.Add(harness.Provider.CurrentSessionId);
            await harness.Provider.StopAsync(Harness.Token);
            await harness.Provider.StartAsync(Harness.Token);
        }

        Assert.All(sessions, s => Assert.Matches(AtEpoch, s));
        Assert.Equal(sessions.Count, sessions.Distinct().Count());
    }

    [Fact]
    public async Task Restart_produces_the_same_content_under_a_new_session()
    {
        await using var harness = await Harness.StartedAsync(seed: 11);
        var firstSession = harness.Provider.CurrentSessionId;
        var first = await harness.RunPeriodsAsync(5);
        await harness.Provider.StopAsync(Harness.Token);
        await harness.AssertCompletedAsync();

        await harness.Provider.StartAsync(Harness.Token);
        var secondSession = harness.Provider.CurrentSessionId;
        harness.Open();
        var second = await harness.RunPeriodsAsync(5);

        Assert.Matches("^run-20260101T000005000Z-[0-9a-f]{8}$", secondSession);
        Assert.NotEqual(firstSession, secondSession);
        Assert.All(second, r => Assert.Equal(secondSession, r.SourceSessionId));

        // Same observation IDs and payloads; source times restart on the new session's grid (five periods later).
        Assert.Equal(
            first.Select(r => (r.EntityId, r.ObservationId, Payload(r), r.SourceTimestamp!.Value.AddSeconds(5))),
            second.Select(r => (r.EntityId, r.ObservationId, Payload(r), r.SourceTimestamp!.Value)));
    }

    private static string Payload(IncomingReport report) => JsonSerializer.Serialize(report.Data);
}
