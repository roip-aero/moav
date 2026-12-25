using System.Text.Json;
using System.Text.Json.Nodes;
using Moav.Client;
using Moav.Contracts.History;
using Moav.Contracts.Identity;
using Moav.Contracts.Observations;
using Moav.Contracts.Quality;
using Moav.Contracts.Serialization;
using Moav.Contracts.Subscriptions;
using Moav.Contracts.System;
using Moav.Provider.SyntheticUavB;

namespace Moav.Provider.Conformance.Tests.Gateway;

/// <summary>
/// Every row of simulation.md#anomaly-tests through real providers, real ingestion, current state, recorded history and the
/// public diagnostics. All three sources are paused and then stepped, so every count is exact.
/// </summary>
public sealed class AnomalyMatrixTests
{
    private const string A = "demo.uav-a";
    private const string B = "demo.uav-b";
    private const string Station = "demo.station";

    /// <summary>Reports every source produces before the injection.</summary>
    private const int Baseline = 2;

    private static readonly StreamKey Score = new(B, "unit-b", "b.review-score");
    private static readonly StreamKey Verdict = new(B, "unit-b", "b.review-verdict");
    private static readonly StreamKey Note = new(B, "unit-b", "b.review-note");
    private static readonly StreamKey Level = new(A, "unit-a", "a.level");
    private static readonly StreamKey Queue = new(Station, "desk-1", "station.depth");
    private static readonly ReportKey Inspection = new(B, "unit-b", "b.inspection");

    /// <summary>B's source counts after its baseline and the injection, and what the gateway counts for the injection.</summary>
    private sealed record Counts(
        int Attempted, int Suppressed, int Emitted, int Duplicate, int Delayed, int Malformed,
        int Accepted, int Rejected, int Duplicates = 0, int OutOfOrder = 0);

    private sealed record Row(string Scenario, int Steps, Counts Expected, Func<Run, Task> Outcome)
    {
        /// <summary>Makes an optional field of B required, through the supported replacement catalog.</summary>
        public bool RequireNote { get; init; }

        /// <summary>Sources that are paused like B and stepped once after the injection.</summary>
        public IReadOnlyList<string> Witnesses { get; init; } = [A, Station];

        /// <summary>Time that passes on the gateway clock between the injection and the witnesses' reports.</summary>
        public TimeSpan Ageing { get; init; }

        /// <summary>Runs after the scenario is selected and before the injection is stepped.</summary>
        public Func<Run, Task> Arrange { get; init; } = _ => Task.CompletedTask;
    }

    private sealed class Run(GatewayHost gateway)
    {
        public GatewayHost Gateway { get; } = gateway;

        public IReadOnlyList<ReportObservation> Before { get; set; } = [];

        public CurrentSignalState ScoreBefore { get; set; } = null!;

        public ISignalSubscription? Slow { get; set; }

        public ISignalSubscription? Latest { get; set; }
    }

    private static readonly Dictionary<string, Row> Rows = new(StringComparer.Ordinal)
    {
        ["suppress optional field"] = new("suppress-field", 1, new(3, 0, 3, 0, 0, 0, 1, 0), async run =>
        {
            var gateway = run.Gateway;
            Assert.Equal(Availability.Absent, (await gateway.CurrentAsync(Note)).Latest!.Availability);
            Assert.Equal(Availability.Present, (await gateway.CurrentAsync(Score)).Latest!.Availability);

            // Six seconds after the last note, two after the last score: only the absent field ages.
            Assert.Equal(Freshness.Stale, (await gateway.CurrentAsync(Note)).Freshness);
            Assert.Equal(Freshness.Fresh, (await gateway.CurrentAsync(Score)).Freshness);
            Assert.Equal("connected", (await gateway.HealthAsync(B)).Connectivity);
        })
        {
            // Six seconds after the last note and two after the last score.
            Arrange = run =>
            {
                run.Gateway.Clock.Advance(TimeSpan.FromSeconds(4));
                return Task.CompletedTask;
            },
            Ageing = TimeSpan.FromSeconds(2),
        },

        ["suppress all production"] = new("silent", 3, new(5, 3, 2, 0, 0, 0, 0, 0), async run =>
        {
            var gateway = run.Gateway;
            Assert.Equal(Freshness.Stale, (await gateway.CurrentAsync(Score)).Freshness);
            Assert.Equal(run.ScoreBefore.Latest!.ObservationRef, (await gateway.CurrentAsync(Score)).Latest!.ObservationRef);
            Assert.Equal("connected", (await gateway.HealthAsync(B)).Connectivity);
            await gateway.RecordedAsync(Inspection, Baseline);
        })
        {
            Ageing = TimeSpan.FromSeconds(6),
        },

        ["repeat observation ID"] = new("duplicate", 1, new(4, 0, 4, 1, 0, 0, 2, 0, Duplicates: 1), async run =>
        {
            var recorded = await run.Gateway.RecordedAsync(Inspection, Baseline + 2);
            var (original, repeat) = (recorded[^2], recorded[^1]);
            Assert.Equal(original.ObservationId, repeat.ObservationId);
            Assert.Equal(original.SourceSessionId, repeat.SourceSessionId);
            Assert.False(original.Flags.HasFlag(ObservationFlags.Duplicate));
            Assert.True(repeat.Flags.HasFlag(ObservationFlags.Duplicate));
            var current = await run.Gateway.CurrentAsync(Score);
            Assert.Equal(original.ObservationRef, current.Latest!.ObservationRef);
            Assert.Equal(original.ReceivedTimestamp, current.Latest.ReceivedTimestamp);
        }),

        // The gateway counts out-of-order signal observations: one for each of the late report's five signals.
        ["delay an older observation"] = new("late", 2, new(4, 0, 4, 0, 1, 0, 2, 0, OutOfOrder: 5), async run =>
        {
            var recorded = await run.Gateway.RecordedAsync(Inspection, Baseline + 2);
            var (newer, late) = (recorded[^2], recorded[^1]);
            Assert.Equal("b-4", newer.ObservationId);
            Assert.Equal("b-3", late.ObservationId);
            Assert.True(late.SourceTimestamp < newer.SourceTimestamp);
            Assert.True(late.Flags.HasFlag(ObservationFlags.OutOfOrder));
            Assert.Equal(newer.ObservationRef, (await run.Gateway.CurrentAsync(Score)).Latest!.ObservationRef);
        }),

        ["invalid type"] = new("malformed", 2, new(4, 0, 4, 0, 0, 2, 0, 2), RejectedAtomicallyAsync),

        ["required field missing"] = new("suppress-field", 2, new(4, 0, 4, 0, 0, 0, 0, 2), RejectedAtomicallyAsync)
        {
            RequireNote = true,
        },

        ["schema-permitted null"] = new("null", 1, new(3, 0, 3, 0, 0, 0, 1, 0), async run =>
        {
            var state = await run.Gateway.CurrentAsync(Score);
            Assert.Equal(Availability.Null, state.Latest!.Availability);
            Assert.Equal(Validity.Valid, state.Latest.Validity);
            Assert.Equal(run.ScoreBefore.Latest!.ObservationRef, state.LastValid!.ObservationRef);
        }),

        ["unexpected range"] = new("out-of-range", 1, new(3, 0, 3, 0, 0, 0, 1, 0), async run =>
        {
            var latest = (await run.Gateway.CurrentAsync(Score)).Latest!;
            Assert.Equal(9999, latest.Value!.Value.GetInt32());
            Assert.Equal(Validity.Valid, latest.Validity);
            Assert.Equal(ObservationFlags.OutsideExpectedRange, latest.Flags);
        }),

        ["omit source time"] = new("no-source-time", 1, new(3, 0, 3, 0, 0, 0, 1, 0), async run =>
        {
            var latest = (await run.Gateway.CurrentAsync(Score)).Latest!;
            Assert.Null(latest.SourceTimestamp);
            Assert.True(latest.Flags.HasFlag(ObservationFlags.SourceTimeUnavailable));
            Assert.Equal(latest.ReceivedTimestamp, latest.EffectiveTimestamp);
        }),

        ["interrupt one source"] = new("interrupted", 0, new(8, 6, 2, 0, 0, 0, 0, 0), async run =>
        {
            var gateway = run.Gateway;
            var health = await gateway.HealthAsync(B);
            Assert.Equal("reconnecting", health.Connectivity);
            Assert.Equal("unavailable", health.Activity);
            Assert.Equal(Freshness.Stale, (await gateway.CurrentAsync(Score)).Freshness);
            foreach (var (origin, stream) in new[] { (A, Level), (Station, Queue) })
            {
                Assert.Equal("connected", (await gateway.HealthAsync(origin)).Connectivity);
                Assert.Equal(Freshness.Fresh, (await gateway.CurrentAsync(stream)).Freshness);
            }

            Assert.Equal("degraded", (await gateway.Client.GetSystemHealthAsync(TestContext.Current.CancellationToken)).Status);
        })
        {
            // A disconnected source accepts no step, so B runs on the clock while its events are discarded.
            Arrange = run => RunOnClockAsync(run, seconds: 6),
        },

        ["burst and slow consumer"] = new("burst", 1, new(7, 0, 7, 0, 0, 0, 5, 0), async run =>
        {
            var gateway = run.Gateway;

            // Nothing was delivered before the batch delay elapses on the gateway clock, so the two-item queue overflowed.
            await GatewayHost.UntilAsync(
                () =>
                {
                    gateway.Clock.Advance(TimeSpan.FromMilliseconds(100));
                    return Task.FromResult(run.Slow!.LastDeliveryGap is not null);
                },
                "a delivery gap");
            var gap = run.Slow!.LastDeliveryGap!;
            Assert.True(gap.Closed);
            Assert.Equal(5, gap.Lost);
            Assert.Equal(5, run.Slow.LostObservations);

            // The coalescing consumer of the same stream gets the newest value only, without loss.
            var recorded = await gateway.RecordedAsync(Inspection, Baseline + 5);
            await using var batches = run.Latest!.ReadAllAsync(TestContext.Current.CancellationToken).GetAsyncEnumerator();
            var next = batches.MoveNextAsync().AsTask();
            await GatewayHost.UntilAsync(
                () =>
                {
                    gateway.Clock.Advance(TimeSpan.FromMilliseconds(100));
                    return Task.FromResult(next.IsCompleted);
                },
                "the coalesced value");
            Assert.True(await next);
            Assert.Equal(recorded[^1].ObservationRef, Assert.Single(batches.Current.Observations).ObservationRef);
            Assert.Null(run.Latest.LastDeliveryGap);
        })
        {
            Arrange = async run =>
            {
                var token = TestContext.Current.CancellationToken;
                run.Slow = await run.Gateway.Client.SubscribeSignalsAsync(
                    [Score], new SignalSubscriptionOptions { Delivery = DeliveryMode.EveryObservation, IncludeSnapshot = false }, token);
                run.Latest = await run.Gateway.Client.SubscribeSignalsAsync(
                    [Score], new SignalSubscriptionOptions { Delivery = DeliveryMode.Latest, IncludeSnapshot = false }, token);
            },
        },

        ["pause versus silence"] = new("silent", 0, new(5, 3, 2, 0, 0, 0, 0, 0), async run =>
        {
            var silent = await run.Gateway.HealthAsync(B);
            var paused = await run.Gateway.HealthAsync(Station);
            Assert.Equal(("connected", "silent"), (silent.Connectivity, silent.Activity));
            Assert.Equal(("connected", "paused"), (paused.Connectivity, paused.Activity));
            Assert.NotEqual(silent.ReasonCode, paused.ReasonCode);
            Assert.Equal(Baseline, (await run.Gateway.CountsAsync(Station)).Attempted);
        })
        {
            // B runs on its own clock and stays silent; the station stays paused over the same time.
            Arrange = run => RunOnClockAsync(run, seconds: 3),
            Witnesses = [A],
        },
    };

    public static TheoryData<string> RowNames() => new(Rows.Keys);

    [Theory]
    [MemberData(nameof(RowNames))]
    public async Task Injection_has_its_required_gateway_outcome(string name)
    {
        var row = Rows[name];
        var settings = new Dictionary<string, string?>
        {
            ["Provider:Type"] = "Demo",
            ["Provider:Seed"] = "17",
            ["Ingestion:SubscriptionQueueCapacity"] = "2",
        };
        using var catalog = row.RequireNote ? new TemporaryCatalog() : null;
        if (catalog is not null)
        {
            // A replacement catalog applies to a standalone source.
            settings["Provider:Type"] = "SyntheticUavB";
            settings["Provider:CatalogPath"] = catalog.Path;
        }

        // A replacement catalog runs B alone.
        var witnesses = catalog is null ? row.Witnesses : [];
        string[] sources = catalog is null ? [A, Station, B] : [B];
        await using var gateway = await GatewayHost.StartAsync(settings);
        var run = new Run(gateway);

        foreach (var origin in sources)
        {
            await gateway.ControlAsync(origin, Prefix(origin) + "pause");
        }

        // Stepping moves logical source time ahead of a standing clock; keep every source time in the past.
        gateway.Clock.Advance(TimeSpan.FromMinutes(1));
        foreach (var origin in sources)
        {
            await gateway.ControlAsync(origin, Prefix(origin) + "step", new { count = Baseline });
        }

        var baseline = Baseline * sources.Length;
        await GatewayHost.UntilAsync(async () => (await gateway.GatewayCountsAsync()).Accepted == baseline, "the baseline");
        run.Before = await gateway.RecordedAsync(Inspection, Baseline);
        run.ScoreBefore = await gateway.CurrentAsync(Score);
        var verdictBefore = await gateway.CurrentAsync(Verdict);

        await gateway.ControlAsync(B, "b.sim.scenario", new { scenario = row.Scenario });
        await row.Arrange(run);
        if (row.Steps > 0)
        {
            await gateway.ControlAsync(B, "b.sim.step", new { count = row.Steps });
        }

        await GatewayHost.UntilAsync(
            async () => (await gateway.CountsAsync(B)) is var c
                && c.Attempted == row.Expected.Attempted && c.Emitted == row.Expected.Emitted
                && c.Suppressed == row.Expected.Suppressed,
            $"B's production counts for {name}");
        await GatewayHost.UntilAsync(
            async () => (await gateway.GatewayCountsAsync()) is var c
                && c.Accepted + c.Rejected == baseline + row.Expected.Accepted + row.Expected.Rejected,
            $"the gateway to classify {name}");

        // The untouched sources keep advancing.
        gateway.Clock.Advance(row.Ageing);
        foreach (var origin in witnesses)
        {
            await gateway.ControlAsync(origin, Prefix(origin) + "step", new { count = 1 });
        }

        var accepted = baseline + row.Expected.Accepted + witnesses.Count;
        await GatewayHost.UntilAsync(async () => (await gateway.GatewayCountsAsync()).Accepted == accepted, "the witnesses");
        await row.Outcome(run);

        var expected = row.Expected;
        Assert.Equal(
            new OriginCounters(B, expected.Attempted, expected.Suppressed, expected.Emitted, expected.Duplicate,
                expected.Delayed, expected.Malformed),
            await gateway.CountsAsync(B));
        Assert.Equal(
            new GatewayCounters(accepted, expected.Rejected, expected.Duplicates, 0, expected.OutOfOrder, 0),
            await gateway.GatewayCountsAsync());
        await gateway.RecordedAsync(Inspection, Baseline + expected.Accepted);
        if (expected.Accepted == 0)
        {
            Assert.Equal(verdictBefore.Latest!.ObservationRef, (await gateway.CurrentAsync(Verdict)).Latest!.ObservationRef);
        }
    }

    /// <summary>Resumes B and lets it run for whole periods, discarding every event.</summary>
    private static async Task RunOnClockAsync(Run run, int seconds)
    {
        await run.Gateway.ControlAsync(B, "b.sim.resume");
        for (var second = 1; second <= seconds; second++)
        {
            run.Gateway.Clock.Advance(TimeSpan.FromSeconds(1));
            await GatewayHost.UntilAsync(
                async () => (await run.Gateway.CountsAsync(B)).Suppressed == second, "a discarded event");
        }
    }

    /// <summary>The whole report is refused: no sibling signal moves, nothing is recorded and one warning is logged.</summary>
    private static async Task RejectedAtomicallyAsync(Run run)
    {
        var gateway = run.Gateway;
        var recorded = await gateway.RecordedAsync(Inspection, Baseline);
        Assert.Equal(run.Before.Select(r => r.ObservationRef), recorded.Select(r => r.ObservationRef));
        var score = await gateway.CurrentAsync(Score);
        Assert.Equal(run.ScoreBefore.Latest!.ObservationRef, score.Latest!.ObservationRef);
        Assert.Equal(run.ScoreBefore.Latest.Value!.Value.GetRawText(), score.Latest.Value!.Value.GetRawText());
        Assert.Equal(recorded[^1].ObservationRef, (await gateway.CurrentAsync(Verdict)).Latest!.ObservationRef);
        var warning = Assert.Single(gateway.Warnings, w => w.StartsWith("Report rejected", StringComparison.Ordinal));
        Assert.Contains("SCHEMA_VIOLATION", warning, StringComparison.Ordinal);
    }

    private static string Prefix(string origin) => origin switch
    {
        A => "a.sim.",
        B => "b.sim.",
        _ => "station.sim.",
    };

    private sealed class TemporaryCatalog : IDisposable
    {
        public TemporaryCatalog()
        {
            using var provider = new ProviderHandle();
            var catalog = provider.Catalog;
            var report = catalog.Schemas.Single(s => s.SchemaId == "b.inspection");
            var schema = JsonNode.Parse(report.Schema.GetRawText())!;
            schema["properties"]!["summary"]!["required"]!.AsArray().Add("note");
            var changed = catalog with
            {
                Schemas = [.. catalog.Schemas.Select(s => s == report ? s with { Schema = JsonSerializer.SerializeToElement(schema) } : s)],
            };
            File.WriteAllText(Path, JsonSerializer.Serialize(changed, MoavJson.Options));
        }

        public string Path { get; } = System.IO.Path.GetTempFileName();

        public void Dispose() => File.Delete(Path);

        private sealed class ProviderHandle : IDisposable
        {
            private readonly SyntheticUavBProvider provider = new();

            public Moav.Provider.Abstractions.ProviderCatalog Catalog =>
                provider.LoadCatalogAsync(CancellationToken.None).AsTask().GetAwaiter().GetResult();

            public void Dispose() => provider.DisposeAsync().AsTask().GetAwaiter().GetResult();
        }
    }
}
