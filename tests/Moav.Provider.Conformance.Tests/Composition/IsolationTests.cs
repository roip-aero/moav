using System.Runtime.CompilerServices;
using Moav.Contracts.Errors;
using Moav.Contracts.Requests;
using Moav.Provider.Abstractions;
using Moav.Provider.Conformance.Tests.Harness;
using Moav.Provider.Demo;

namespace Moav.Provider.Conformance.Tests.Composition;

public sealed partial class CompositionTests
{
    private sealed class FaultedStream : IReportSource
    {
        public async IAsyncEnumerable<IncomingReport> ReadAsync([EnumeratorCancellation] CancellationToken cancellationToken)
        {
            await Task.Yield();
            cancellationToken.ThrowIfCancellationRequested();
            throw new IOException("Scripted fault");
#pragma warning disable CS0162 // The iterator needs a yield.
            yield break;
#pragma warning restore CS0162
        }
    }

    private sealed class BlockedStream : IReportSource
    {
        public async IAsyncEnumerable<IncomingReport> ReadAsync([EnumeratorCancellation] CancellationToken cancellationToken)
        {
            await Task.Delay(Timeout.Infinite, cancellationToken);
            yield break;
        }
    }

    public static TheoryData<DemoRole, string> Impairments()
    {
        var data = new TheoryData<DemoRole, string>();
        foreach (var role in Enum.GetValues<DemoRole>())
        {
            foreach (var impairment in new[] { "paused", "interrupted", "faulted", "blocked" })
            {
                data.Add(role, impairment);
            }
        }

        return data;
    }

    [Theory]
    [MemberData(nameof(Impairments))]
    public async Task An_impaired_source_does_not_stall_the_other_two(DemoRole role, string impairment)
    {
        await using var trio = new RealTrio(change: source => source.Role != role ? source : impairment switch
        {
            "faulted" => source with { Stream = new FaultedStream() },
            "blocked" => source with { Stream = new BlockedStream() },
            _ => source,
        });
        var impaired = trio.All[(int)role];
        await trio.StartAsync();
        await using var reader = trio.Demo.ReadAsync(Token).GetAsyncEnumerator(Token);
        if (impairment == "paused")
        {
            await trio.ExecuteAsync(impaired, "pause");
        }
        else if (impairment == "interrupted")
        {
            await trio.ExecuteAsync(impaired, "scenario", """{"scenario":"interrupted"}""");
        }

        var received = new List<IncomingReport>();
        for (var tick = 0; tick < 4; tick++)
        {
            trio.Advance();
            received.Add(await Next(reader));
            received.Add(await Next(reader));
        }

        foreach (var source in trio.All.Where(s => s != impaired))
        {
            Assert.Equal(
                Enumerable.Range(1, 4).Select(i => Sources.Epoch.AddSeconds(i)),
                received.Where(r => r.ProviderId == source.Origin).Select(r => r.SourceTimestamp!.Value));
        }

        if (impairment == "faulted")
        {
            // The faulted pump reports on its own worker.
            Assert.True(SpinWait.SpinUntil(
                () => trio.Demo.Current.Sources[(int)role].Connectivity == SourceConnectivity.Faulted, Limit));
        }

        var health = trio.Demo.Current.Sources[(int)role];
        Assert.Equal(impaired.Origin, health.ProviderId);
        switch (impairment)
        {
            case "paused":
                Assert.Equal(SourceActivity.Paused, health.Activity);
                break;
            case "interrupted":
                Assert.Equal(SourceConnectivity.Reconnecting, health.Connectivity);
                break;
            case "faulted":
                Assert.Equal(SourceConnectivity.Faulted, health.Connectivity);
                break;
        }
    }

    [Fact]
    public async Task Unread_backlog_is_bounded_and_keeps_arrival_order()
    {
        const int capacity = 2;
        await using var trio = new RealTrio(capacity, sourceCapacity: capacity);
        await trio.StartAsync();

        // A source has met backpressure once its buffer and merge queue are full and it holds one more, unadmitted report.
        static bool Blocked(SyntheticCounts c) => c.Emitted >= 2 * capacity && c.Attempted - c.Emitted - c.Suppressed == 1;
        SyntheticCounts[] held = [];
        var unchanged = 0;
        var started = TimeProvider.System.GetTimestamp();
        while (unchanged < 25 || !held.All(Blocked))
        {
            Assert.True(TimeProvider.System.GetElapsedTime(started) < Sources.Limit, "The producers never all blocked.");
            trio.Advance();
            await Task.Delay(10, Token);
            SyntheticCounts[] now = [.. trio.Demo.GetCounts()];
            unchanged = now.SequenceEqual(held) ? unchanged + 1 : 0;
            held = now;
        }

        // More logical time without a reader changes nothing: the merge queue, the source buffer and one report in each
        // hand-over are all a source can hold.
        for (var i = 0; i < 100; i++)
        {
            trio.Advance();
        }

        await Task.Delay(100, Token);
        Assert.Equal(held, trio.Demo.GetCounts());
        const int bound = (2 * capacity) + 3;
        Assert.All(held, c => Assert.InRange(c.Attempted, (2 * capacity) + 1, bound));

        await using var reader = trio.Demo.ReadAsync(Token).GetAsyncEnumerator(Token);
        var received = new List<IncomingReport>();
        while (received.Count < 60)
        {
            received.Add(await Next(reader));
        }

        // Production resumed where it stopped, on every source.
        Assert.All(trio.Demo.GetCounts().Zip(held), pair => Assert.True(pair.First.Emitted > pair.Second.Emitted));

        foreach (var source in trio.All)
        {
            var times = received.Where(r => r.ProviderId == source.Origin).Select(r => r.SourceTimestamp!.Value).ToArray();
            Assert.NotEmpty(times);
            Assert.Equal(Enumerable.Range(1, times.Length).Select(i => Sources.Epoch.AddSeconds(i)), times);
        }
    }

    [Theory]
    [InlineData(DemoRole.UavA)]
    [InlineData(DemoRole.UavB)]
    [InlineData(DemoRole.Station)]
    public async Task Operations_sessions_health_and_counts_reach_only_the_owner(DemoRole role)
    {
        await using var trio = new RealTrio();
        var owner = trio.All[(int)role];
        await trio.StartAsync();
        await using var reader = trio.Demo.ReadAsync(Token).GetAsyncEnumerator(Token);
        trio.Advance();
        var first = new[] { await Next(reader), await Next(reader), await Next(reader) };
        foreach (var report in first)
        {
            Assert.Equal(1, trio.Demo.ConfirmedGeneration(report.ProviderId, report.SourceSessionId!));
            foreach (var source in trio.All.Where(s => s.Origin != report.ProviderId))
            {
                Assert.Null(trio.Demo.ConfirmedGeneration(source.Origin, report.SourceSessionId!));
            }

            Assert.Null(trio.Demo.ConfirmedGeneration("demo.unknown", report.SourceSessionId!));
        }

        Assert.Equal(trio.All.Select(s => s.Origin), trio.Demo.GetCounts().Select(c => c.ProviderId));

        await trio.ExecuteAsync(owner, "pause");

        Assert.Equal(
            trio.All.Select(s => s == owner ? SourceActivity.Paused : SourceActivity.Active),
            trio.Demo.Current.Sources.Select(s => s.Activity));
    }

    [Fact]
    public async Task Unknown_or_mismatched_origins_are_rejected_without_broadcast()
    {
        await using var trio = new RealTrio();
        await trio.StartAsync();
        foreach (var (origin, operation) in new[]
        {
            ("demo.unknown", "a.sim.pause"),
            ("demo.uav-a", "b.sim.pause"),
            ("demo.uav-b", "station.sim.pause"),
            ("demo.station", "a.sim.pause"),
            ("demo.uav-a", "a.sim.unknown"),
        })
        {
            var result = await trio.Demo.ExecuteAsync(
                RealSource.Invocation(origin, operation), new Progress<RequestProgress>(), Token);
            Assert.Equal(ErrorCodes.UnknownOperation, result.Error?.Code);
        }

        Assert.All(trio.Demo.Current.Sources, s => Assert.Equal(SourceActivity.Active, s.Activity));
    }

    [Fact]
    public async Task A_station_scenario_leaves_both_uav_sequences_identical_to_a_control_run()
    {
        var control = await RunAsync(scenario: false);
        var changed = await RunAsync(scenario: true);

        Assert.Equal(control.Where(r => r.Origin != "demo.station"), changed.Where(r => r.Origin != "demo.station"));
        Assert.Contains(control, r => r.Origin == "demo.station");
        Assert.DoesNotContain(changed, r => r.Origin == "demo.station");

        static async Task<(string Origin, DateTimeOffset? Time, string? Id, string Data)[]> RunAsync(bool scenario)
        {
            await using var trio = new RealTrio();
            await trio.StartAsync();
            await using var reader = trio.Demo.ReadAsync(Token).GetAsyncEnumerator(Token);
            if (scenario)
            {
                await trio.ExecuteAsync(trio.Station, "scenario", """{"scenario":"silent"}""");
            }

            var received = new List<IncomingReport>();
            for (var tick = 0; tick < 6; tick++)
            {
                trio.Advance();
                for (var i = 0; i < (scenario ? 2 : 3); i++)
                {
                    received.Add(await Next(reader));
                }
            }

            // Grouped by origin: the fair merge does not fix the interleaving of independent sources.
            return [.. received.OrderBy(r => r.ProviderId, StringComparer.Ordinal)
                .Select(r => (r.ProviderId, r.SourceTimestamp, r.ObservationId, r.Data.GetRawText()))];
        }
    }
}
