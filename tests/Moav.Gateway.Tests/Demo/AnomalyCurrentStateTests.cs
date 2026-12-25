using System.Text.Json;
using System.Text.Json.Nodes;
using Moav.Contracts.History;
using Moav.Contracts.Observations;
using Moav.Contracts.Quality;
using Moav.Contracts.Serialization;
using Moav.Contracts.System;

namespace Moav.Gateway.Tests.Demo;

/// <summary>
/// OBS-02, verification.md workflow 3: duplicate, late, malformed and no-source-time, injected into each of the three sources
/// in turn through its registered scenario operation. Every source is paused and stepped, so the recorded occurrences, their
/// flags, the diagnostics and current state are all exact.
/// </summary>
public sealed class AnomalyCurrentStateTests
{
    private const string A = DemoGateway.A;
    private const string B = DemoGateway.B;
    private const string Station = DemoGateway.Station;

    private static readonly string[] Origins = [A, B, Station];

    public static TheoryData<string, string> Cases()
    {
        var cases = new TheoryData<string, string>();
        foreach (var origin in Origins)
        {
            foreach (var scenario in new[] { "duplicate", "late", "malformed", "no-source-time" })
            {
                cases.Add(origin, scenario);
            }
        }

        return cases;
    }

    [Theory]
    [MemberData(nameof(Cases))]
    public async Task Injection_is_flagged_or_rejected_and_leaves_current_state_alone(string origin, string scenario)
    {
        await using var gateway = await DemoGateway.StartAsync(manualClock: true);
        var source = await Source.DiscoverAsync(gateway, origin);
        var others = new List<Source>();
        foreach (var other in Origins.Where(o => o != origin))
        {
            others.Add(await Source.DiscoverAsync(gateway, other));
        }

        foreach (var each in Origins)
        {
            await gateway.ControlAsync(each, "pause");
        }

        // Stepping moves logical source time ahead of a standing clock; keep every source time in the past.
        gateway.Clock!.Advance(TimeSpan.FromMinutes(1));
        foreach (var each in Origins)
        {
            await gateway.ControlAsync(each, "step", new { count = 1 });
        }

        await WaitForAsync(gateway, accepted: 3, rejected: 0);
        var baseline = Assert.Single(await source.RecordedAsync(gateway, 1));
        var stateBefore = await source.CurrentAsync(gateway);
        var othersBefore = await ReferencesAsync(gateway, others);

        // Source A holds a late report until two newer ones have passed; B and the station hold it for one.
        var steps = scenario == "late" ? (origin == A ? 3 : 2) : 1;
        await gateway.ControlAsync(origin, "scenario", new { scenario });
        await gateway.ControlAsync(origin, "step", new { count = steps });

        // Occurrences the gateway receives for the injection: a duplicate adds one, a malformed report is refused.
        var admitted = scenario switch
        {
            "duplicate" => 2,
            "late" => steps,
            "malformed" => 0,
            _ => 1,
        };
        var rejected = scenario == "malformed" ? 1 : 0;
        await WaitForAsync(gateway, accepted: 3 + admitted, rejected);
        var recorded = await source.RecordedAsync(gateway, 1 + admitted);
        var current = await source.CurrentAsync(gateway);

        Assert.Equal(baseline.ObservationRef, recorded[0].ObservationRef);
        Assert.Equal(ObservationFlags.None, recorded[0].Flags);
        switch (scenario)
        {
            case "duplicate":
                var (original, repeat) = (recorded[1], recorded[2]);
                Assert.Equal(original.ObservationId, repeat.ObservationId);
                Assert.Equal(ObservationFlags.None, original.Flags);
                Assert.Equal(ObservationFlags.Duplicate, repeat.Flags);
                AssertCurrentIs(current, original);
                break;

            case "late":
                var (newest, late) = (recorded[^2], recorded[^1]);
                Assert.All(recorded.Take(recorded.Count - 1), r => Assert.Equal(ObservationFlags.None, r.Flags));
                Assert.Equal(ObservationFlags.OutOfOrder, late.Flags);
                Assert.True(late.SourceTimestamp < newest.SourceTimestamp);
                AssertCurrentIs(current, newest);
                break;

            case "malformed":
                Assert.Equal(Fingerprint(stateBefore), Fingerprint(current));
                var warning = Assert.Single(gateway.Warnings, w => w.StartsWith("Report rejected", StringComparison.Ordinal));
                Assert.Contains("(SCHEMA_VIOLATION)", warning, StringComparison.Ordinal);
                break;

            default:
                // Accepted and current, on receipt time, and saying so.
                var untimed = recorded[1];
                Assert.Null(untimed.SourceTimestamp);
                Assert.Equal(ObservationFlags.SourceTimeUnavailable, untimed.Flags);
                AssertCurrentIs(current, untimed);
                Assert.All(current, state =>
                {
                    Assert.Null(state.Latest!.SourceTimestamp);
                    Assert.Equal(state.Latest.ReceivedTimestamp, state.Latest.EffectiveTimestamp);
                    Assert.Equal(ObservationFlags.SourceTimeUnavailable, state.Latest.Flags);
                });
                break;
        }

        if (scenario != "no-source-time")
        {
            Assert.All(current, state => Assert.Equal(ObservationFlags.None, state.Latest!.Flags));
        }

        Assert.Equal(othersBefore, await ReferencesAsync(gateway, others));

        var diagnostics = await gateway.GetAsync<SystemDiagnostics>("system/diagnostics");
        var duplicates = scenario == "duplicate" ? 1 : 0;
        // The gateway counts out-of-order signal observations: one for each signal of the late report.
        var outOfOrder = scenario == "late" ? current.Count : 0;
        Assert.Equal(new GatewayCounters(3 + admitted, rejected, duplicates, 0, outOfOrder, 0), diagnostics.Gateway);

        var attempted = 1 + (scenario == "duplicate" ? 2 : steps);
        Assert.Equal(
            new OriginCounters(origin, attempted, 0, attempted, duplicates, scenario == "late" ? 1 : 0, rejected),
            diagnostics.Sources.Single(s => s.ProviderId == origin));
        Assert.All(diagnostics.Sources.Where(s => s.ProviderId != origin),
            s => Assert.Equal(new OriginCounters(s.ProviderId, 1, 0, 1, 0, 0, 0), s));
    }

    private static void AssertCurrentIs(IReadOnlyList<CurrentSignalState> current, ReportObservation report) =>
        Assert.All(current, state => Assert.Equal(report.ObservationRef, state.Latest!.ObservationRef));

    private static IReadOnlyList<string> Fingerprint(IReadOnlyList<CurrentSignalState> states) =>
        [.. states.Select(state => JsonSerializer.Serialize(state, MoavJson.Options))];

    private static async Task<IReadOnlyList<string>> ReferencesAsync(DemoGateway gateway, IEnumerable<Source> sources)
    {
        var references = new List<string>();
        foreach (var source in sources)
        {
            references.AddRange((await source.CurrentAsync(gateway)).Select(s => s.Latest!.ObservationRef));
        }

        return references;
    }

    private static Task WaitForAsync(DemoGateway gateway, long accepted, long rejected) => DemoGateway.UntilAsync(
        async () => (await gateway.GetAsync<SystemDiagnostics>("system/diagnostics")).Gateway is var c
            && c.Accepted == accepted && c.Rejected == rejected,
        $"{accepted} accepted and {rejected} rejected reports");

    /// <summary>One source as the catalog describes it: its report and every signal of that report.</summary>
    private sealed record Source(string ProviderId, string EntityId, string ReportId, IReadOnlyList<string> SignalIds)
    {
        public static async Task<Source> DiscoverAsync(DemoGateway gateway, string providerId)
        {
            var catalog = await gateway.GetAsync<JsonObject>("catalog");
            IEnumerable<JsonNode> Of(string collection) =>
                catalog[collection]!.AsArray().Select(n => n!).Where(n => (string)n["providerId"]! == providerId);
            return new(providerId, (string)Assert.Single(Of("entities"))["id"]!, (string)Assert.Single(Of("reports"))["id"]!,
                [.. Of("signals").Select(s => (string)s["id"]!)]);
        }

        public async Task<IReadOnlyList<CurrentSignalState>> CurrentAsync(DemoGateway gateway) =>
            (await gateway.PostAsync<CurrentSignalsResult>("current/signals/query", new
            {
                streams = SignalIds.Select(id => new { providerId = ProviderId, entityId = EntityId, signalId = id }),
            })).Items;

        /// <summary>Waits until exactly this many reports are recorded, and returns them in admission order.</summary>
        public async Task<IReadOnlyList<ReportObservation>> RecordedAsync(DemoGateway gateway, int count)
        {
            ReportObservation[] found = [];
            await DemoGateway.UntilAsync(
                async () =>
                {
                    var result = await gateway.PostAsync<HistoryResult<ReportKey, ReportObservation>>("history/reports/query", new
                    {
                        streams = new[] { new { providerId = ProviderId, entityId = EntityId, reportId = ReportId } },
                        from = DemoGateway.Epoch.AddHours(-1).UtcDateTime,
                        to = DemoGateway.Epoch.AddHours(1).UtcDateTime,
                        timeBasis = "received",
                    });
                    found = [.. Assert.Single(result.Items).Items.Select(i => i.Observation).OrderBy(o => o.IngestionSequence)];
                    return found.Length >= count;
                },
                $"{count} recorded reports of {ProviderId}");
            Assert.Equal(count, found.Length);
            return found;
        }
    }
}
