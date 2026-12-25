using System.Text.Json;
using Moav.Simulation.Anomalies;

namespace Moav.Simulation.Tests;

/// <summary>Fixed inputs and seed; every count is exact (simulation.md#anomaly-tests).</summary>
public sealed class AnomalyTests
{
    private const int Inputs = 10;

    private static AnomalyItem Item(int n, string report = "test.report") => new(
        "test.source",
        "thing-1",
        report,
        $"obs-{n}",
        Datasets.Start.AddSeconds(n),
        JsonSerializer.SerializeToElement(new { level = n, label = "x", list = Enumerable.Range(1, 2) }),
        TimeSpan.FromSeconds(n));

    private static AnomalyBehavior Behavior(AnomalyKind kind, string? id = null) => new()
    {
        Id = id ?? kind.ToString(),
        Kind = kind,
        Field = kind is >= AnomalyKind.SuppressField and <= AnomalyKind.MissingRequiredField ? "/level" : null,
        Value = kind == AnomalyKind.OutOfRange ? 5000 : null,
        DelayBy = kind == AnomalyKind.DelayOlder ? 1 : null,
        Copies = kind == AnomalyKind.Burst ? 4 : null,
    };

    private static (AnomalyPipeline Pipeline, List<AnomalyEmission> Output) Run(
        AnomalyBehavior[] behaviors, int inputs = Inputs, int capacity = 64)
    {
        var pipeline = new AnomalyPipeline(42, capacity);
        pipeline.Activate(new AnomalyPlan(behaviors));
        var output = Enumerable.Range(1, inputs).SelectMany(n => pipeline.Process(Item(n))).ToList();
        return (pipeline, output);
    }

    private static void AssertCounts(
        AnomalyPipeline pipeline, int attempted, int suppressed, int emitted, int duplicate = 0, int delayed = 0, int malformed = 0)
    {
        var s = pipeline.Statistics;
        Assert.Equal(
            (attempted, suppressed, emitted, duplicate, delayed, malformed),
            (s.Attempted, s.Suppressed, s.Emitted, s.Duplicate, s.Delayed, s.Malformed));
        Assert.Equal(s.Attempted, s.Emitted + s.Suppressed + s.Pending);
    }

    private static string? Level(AnomalyEmission emission) =>
        emission.Item.Data.TryGetProperty("level", out var level) ? level.GetRawText() : null;

    [Fact]
    public void Another_origin_cannot_release_a_delayed_local_report()
    {
        var (pipeline, _) = Run([Behavior(AnomalyKind.DelayOlder) with { Limit = 1 }], inputs: 1);
        Assert.Single(pipeline.Process(Item(2) with { ProviderId = "test.other" }));
        Assert.Equal(["obs-3", "obs-1"], pipeline.Process(Item(3)).Select(e => e.Item.ObservationId));
    }

    [Fact]
    public void Normal_production_passes_through()
    {
        var (pipeline, output) = Run([]);

        AssertCounts(pipeline, 10, 0, 10);
        Assert.Equal(Enumerable.Range(1, 10).Select(n => $"obs-{n}"), output.Select(e => e.Item.ObservationId));
    }

    [Theory]
    [InlineData(AnomalyKind.Silence)]
    [InlineData(AnomalyKind.SuppressReport)]
    public void Silence_and_report_suppression_emit_nothing(AnomalyKind kind)
    {
        var (pipeline, output) = Run([Behavior(kind)]);

        Assert.Empty(output);
        AssertCounts(pipeline, 10, 10, 0);
    }

    [Fact]
    public void Report_suppression_selects_one_report()
    {
        var pipeline = new AnomalyPipeline(42);
        pipeline.Activate(new AnomalyPlan(
            [Behavior(AnomalyKind.SuppressReport) with { Target = new AnomalyTarget(ReportId: "test.other") }]));

        Assert.Single(pipeline.Process(Item(1)));
        Assert.Empty(pipeline.Process(Item(2, "test.other")));
        AssertCounts(pipeline, 2, 1, 1);
    }

    [Theory]
    [InlineData(AnomalyKind.SuppressField, null, 0)]
    [InlineData(AnomalyKind.NullValue, "null", 0)]
    [InlineData(AnomalyKind.OutOfRange, "5000", 0)]
    [InlineData(AnomalyKind.InvalidType, "\"invalid\"", 10)]
    [InlineData(AnomalyKind.MissingRequiredField, null, 10)]
    public void Field_behaviors_change_the_field(AnomalyKind kind, string? expected, int malformed)
    {
        var (pipeline, output) = Run([Behavior(kind)]);

        Assert.All(output, e => Assert.Equal(expected, Level(e)));
        AssertCounts(pipeline, 10, 0, 10, malformed: malformed);
        Assert.Equal(kind == AnomalyKind.SuppressField ? 10 : 0, pipeline.Statistics.SuppressedFields);
    }

    [Fact]
    public void A_missing_field_is_not_a_change_and_nested_pointers_resolve()
    {
        var (pipeline, output) = Run(
            [
                Behavior(AnomalyKind.InvalidType, "absent") with { Field = "/absent" },
                Behavior(AnomalyKind.MissingRequiredField, "nested") with { Field = "/list/0", Limit = 1 },
            ]);

        AssertCounts(pipeline, 10, 0, 10, malformed: 1);
        Assert.Equal("[2]", output[0].Item.Data.GetProperty("list").GetRawText());
    }

    [Fact]
    public void Omitted_source_time()
    {
        var (pipeline, output) = Run([Behavior(AnomalyKind.OmitSourceTime)]);

        Assert.All(output, e => Assert.Null(e.Item.SourceTimestamp));
        AssertCounts(pipeline, 10, 0, 10);
    }

    [Fact]
    public void Repeated_observation_ids()
    {
        var (pipeline, output) = Run([Behavior(AnomalyKind.RepeatObservationId)]);

        AssertCounts(pipeline, 20, 0, 20, duplicate: 10);
        Assert.Equal(["obs-1", "obs-1", "obs-2", "obs-2"], output.Take(4).Select(e => e.Item.ObservationId));
        Assert.Equal([false, true], output.Take(2).Select(e => e.IsDuplicate));
    }

    [Fact]
    public void A_delayed_older_observation_follows_a_newer_one()
    {
        var (pipeline, output) = Run([Behavior(AnomalyKind.DelayOlder) with { Limit = 1 }]);

        AssertCounts(pipeline, 10, 0, 10, delayed: 1);
        Assert.Equal(["obs-2", "obs-1", "obs-3"], output.Take(3).Select(e => e.Item.ObservationId));
        Assert.True(output[1].IsDelayed);
    }

    [Fact]
    public void Burst_emits_distinct_occurrences()
    {
        var (pipeline, output) = Run([Behavior(AnomalyKind.Burst)]);

        AssertCounts(pipeline, 40, 0, 40);
        Assert.Equal(40, output.Select(e => e.Item.ObservationId).Distinct().Count());
    }

    [Fact]
    public void A_full_delay_buffer_counts_the_overflow_as_suppressed()
    {
        var (pipeline, output) = Run([Behavior(AnomalyKind.DelayOlder)], capacity: 3);

        Assert.Empty(output);
        AssertCounts(pipeline, 10, 7, 0, delayed: 3);
        Assert.Equal((7, 3), (pipeline.Statistics.Overflowed, pipeline.Statistics.Pending));

        Assert.Equal(3, pipeline.Flush().Count);
        AssertCounts(pipeline, 10, 7, 3, delayed: 3);
    }

    [Fact]
    public void Stop_returns_to_normal_and_releases_held_occurrences_after_a_newer_one()
    {
        var pipeline = new AnomalyPipeline(42);
        pipeline.Activate(new AnomalyPlan([Behavior(AnomalyKind.DelayOlder, "late") with { DelayBy = 100 }]));
        Assert.Empty(pipeline.Process(Item(1)));

        Assert.True(pipeline.Stop("late"));
        Assert.False(pipeline.Stop("late"));
        var output = pipeline.Process(Item(2));

        Assert.Equal(["obs-2", "obs-1"], output.Select(e => e.Item.ObservationId));
        Assert.Single(pipeline.Process(Item(3)));
        AssertCounts(pipeline, 3, 0, 3, delayed: 1);
    }

    [Fact]
    public void Reset_discards_held_occurrences_visibly()
    {
        var (pipeline, _) = Run([Behavior(AnomalyKind.DelayOlder) with { DelayBy = 100 }], inputs: 2);

        pipeline.Reset(2);

        AssertCounts(pipeline, 2, 2, 0, delayed: 2);
    }

    [Theory]
    [InlineData(3000, null, null, null, new[] { 3, 4, 5, 6, 7, 8, 9, 10 })]
    [InlineData(3000, 2000, null, null, new[] { 3, 4 })]
    [InlineData(0, 1000, 4000, null, new[] { 4, 8 })]
    [InlineData(1000, 1000, 3000, 2, new[] { 1, 4 })]
    public void Timelines_select_logical_windows(int start, int? duration, int? every, int? count, int[] affected)
    {
        var behavior = Behavior(AnomalyKind.SuppressReport) with
        {
            Start = TimeSpan.FromMilliseconds(start),
            Duration = duration is { } d ? TimeSpan.FromMilliseconds(d) : null,
            RepeatEvery = every is { } e ? TimeSpan.FromMilliseconds(e) : null,
            RepeatCount = count,
        };

        var (_, output) = Run([behavior]);

        Assert.Equal(affected, Enumerable.Range(1, 10).Except(output.Select(x => x.Item.Data.GetProperty("level").GetInt32())));
    }

    [Fact]
    public void Activation_is_immediate_and_relative_to_its_time()
    {
        var pipeline = new AnomalyPipeline(42);
        Assert.Single(pipeline.Process(Item(1)));
        pipeline.Activate(new AnomalyPlan([Behavior(AnomalyKind.Silence) with { Duration = TimeSpan.FromSeconds(2) }]), TimeSpan.FromSeconds(2));

        Assert.Empty(pipeline.Process(Item(2)));
        Assert.Empty(pipeline.Process(Item(3)));
        Assert.Single(pipeline.Process(Item(4)));
        pipeline.StopAll();
        AssertCounts(pipeline, 4, 2, 2);
    }

    [Fact]
    public void Probability_and_limit_are_exact_for_a_fixed_seed()
    {
        var behaviors = new[]
        {
            Behavior(AnomalyKind.SuppressReport) with { Probability = 0.2 },
            Behavior(AnomalyKind.RepeatObservationId) with { Probability = 0.5, Limit = 20 },
        };

        var (pipeline, first) = Run(behaviors, inputs: 100);
        var (_, second) = Run(behaviors, inputs: 100);

        Assert.Equal(first.Select(e => e.Item.ObservationId), second.Select(e => e.Item.ObservationId));
        AssertCounts(pipeline, 120, 26, 94, duplicate: 20);
    }

    [Fact]
    public void Composed_behaviors_give_exact_counts()
    {
        var (pipeline, _) = Run(
            [
                Behavior(AnomalyKind.SuppressReport) with { Limit = 2 },
                Behavior(AnomalyKind.InvalidType) with { Limit = 3 },
                Behavior(AnomalyKind.RepeatObservationId) with { Limit = 2 },
                Behavior(AnomalyKind.DelayOlder) with { Limit = 1 },
                Behavior(AnomalyKind.Burst) with { Limit = 1 },
            ]);

        // Inputs 1-2 suppressed. Input 3: malformed, repeated, burst of 4 (5 occurrences), all delayed.
        // Inputs 4-5 malformed, 4 repeated. Inputs 6-10 normal.
        AssertCounts(pipeline, 15, 2, 13, duplicate: 2, delayed: 5, malformed: 8);
    }

    [Theory]
    [InlineData(AnomalyKind.Burst, AnomalyKind.Silence, "type")]
    [InlineData(AnomalyKind.Silence, AnomalyKind.Silence, "id")]
    public void Plans_validate_order_and_identity(AnomalyKind first, AnomalyKind second, string member)
    {
        var exception = Assert.Throws<AnomalyPlanException>(() => new AnomalyPlan([Behavior(first), Behavior(second)]));

        Assert.Equal((1, member), (exception.Index, exception.Member));
    }

    [Fact]
    public void Plans_validate_bounds()
    {
        var valid = Behavior(AnomalyKind.SuppressReport);
        AnomalyBehavior[] invalid =
        [
            valid with { Probability = 1.1 },
            valid with { Probability = double.NaN },
            valid with { Duration = TimeSpan.Zero },
            valid with { RepeatEvery = TimeSpan.FromSeconds(1) },
            valid with { Limit = 0 },
            valid with { Copies = 2 },
            Behavior(AnomalyKind.InvalidType) with { Field = "level" },
            Behavior(AnomalyKind.Burst) with { Copies = 1001 },
        ];

        Assert.All(invalid, behavior => Assert.Throws<AnomalyPlanException>(() => new AnomalyPlan([behavior])));
    }
}
