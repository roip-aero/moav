using Microsoft.Extensions.Time.Testing;
using Moav.Provider.Abstractions;

namespace Moav.Provider.SyntheticUavA.Tests;

public sealed class LifecycleTests
{
    private static SourceHealth Single(ProviderHealthSnapshot snapshot) => Assert.Single(snapshot.Sources);

    [Fact]
    public async Task Health_transitions_are_published_with_time_provider_timestamps()
    {
        await using var harness = new Harness();
        var provider = harness.Provider;
        var events = new List<SourceHealth>();
        provider.HealthChanged += (_, snapshot) => events.Add(Single(snapshot));

        var initial = Single(provider.Current);
        Assert.Equal(("demo.uav-a", SourceConnectivity.Initializing, SourceActivity.Unavailable, Harness.Epoch),
            (initial.ProviderId, initial.Connectivity, initial.Activity, initial.ChangedAt));

        harness.Clock.Advance(TimeSpan.FromSeconds(1));
        await provider.InitializeAsync(Harness.Token);
        harness.Clock.Advance(TimeSpan.FromSeconds(1));
        await provider.StartAsync(Harness.Token);
        harness.Clock.Advance(TimeSpan.FromSeconds(1));
        await provider.StopAsync(Harness.Token);
        harness.Clock.Advance(TimeSpan.FromSeconds(1));
        await provider.ReleaseAsync(Harness.Token);

        Assert.Equal(
            [
                (SourceConnectivity.Connected, SourceActivity.Unavailable, "initialized", Harness.Epoch.AddSeconds(1)),
                (SourceConnectivity.Connected, SourceActivity.Active, "started", Harness.Epoch.AddSeconds(2)),
                (SourceConnectivity.Stopped, SourceActivity.Unavailable, "stopped", Harness.Epoch.AddSeconds(3)),
            ],
            events.Select(e => (e.Connectivity, e.Activity, e.ReasonCode, e.ChangedAt)));
        Assert.Equal(events[^1], Single(provider.Current));
    }

    [Fact]
    public async Task Release_while_running_reports_stopped()
    {
        await using var harness = await Harness.StartedAsync();

        await harness.Provider.ReleaseAsync(Harness.Token);

        var health = Single(harness.Provider.Current);
        Assert.Equal((SourceConnectivity.Stopped, SourceActivity.Unavailable, "released"),
            (health.Connectivity, health.Activity, health.ReasonCode));
    }

    [Fact]
    public async Task Lifecycle_operations_are_idempotent()
    {
        await using var harness = new Harness();
        var provider = harness.Provider;
        var events = 0;
        provider.HealthChanged += (_, _) => events++;

        await provider.InitializeAsync(Harness.Token);
        await provider.InitializeAsync(Harness.Token);
        await provider.StartAsync(Harness.Token);
        await provider.StartAsync(Harness.Token);
        Assert.Equal("run-1", provider.CurrentSessionId);
        harness.Clock.Advance(provider.Period);
        Assert.Equal(2, provider.Statistics.Emitted);

        await provider.StopAsync(Harness.Token);
        await provider.StopAsync(Harness.Token);
        await provider.ReleaseAsync(Harness.Token);
        await provider.ReleaseAsync(Harness.Token);
        await provider.DisposeAsync();
        await provider.DisposeAsync();

        Assert.Equal(3, events);
        Assert.Null(provider.CurrentSessionId);
    }

    [Fact]
    public async Task Start_requires_initialization_and_rejects_a_released_provider()
    {
        await using var harness = new Harness();
        var provider = harness.Provider;

        await Assert.ThrowsAsync<InvalidOperationException>(() => provider.StartAsync(Harness.Token));

        await provider.ReleaseAsync(Harness.Token);
        await Assert.ThrowsAsync<ObjectDisposedException>(() => provider.InitializeAsync(Harness.Token));
        await Assert.ThrowsAsync<ObjectDisposedException>(() => provider.StartAsync(Harness.Token));
        await provider.StopAsync(Harness.Token);
    }

    [Fact]
    public async Task Release_with_a_cancelled_token_still_releases_synchronously()
    {
        await using var harness = await Harness.StartedAsync();
        using var cancelled = new CancellationTokenSource();
        await cancelled.CancelAsync();

        var release = harness.Provider.ReleaseAsync(cancelled.Token);

        Assert.True(release.IsCompletedSuccessfully);
        Assert.Equal(SourceConnectivity.Stopped, Single(harness.Provider.Current).Connectivity);
        harness.Clock.Advance(TimeSpan.FromSeconds(5));
        Assert.Equal(0, harness.Provider.Statistics.Emitted);
    }

    [Fact]
    public async Task Start_and_stop_honour_a_cancelled_token()
    {
        await using var harness = new Harness();
        using var cancelled = new CancellationTokenSource();
        await cancelled.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => harness.Provider.InitializeAsync(cancelled.Token));
        await harness.Provider.InitializeAsync(Harness.Token);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => harness.Provider.StartAsync(cancelled.Token));
        Assert.Null(harness.Provider.CurrentSessionId);
    }

    [Fact]
    public async Task Each_start_opens_a_new_session_that_restarts_generation()
    {
        await using var harness = await Harness.StartedAsync(seed: 5);
        var first = await harness.RunPeriodsAsync(3);
        await harness.Provider.StopAsync(Harness.Token);
        await harness.AssertCompletedAsync();

        await harness.Provider.StartAsync(Harness.Token);
        harness.Open();
        var second = await harness.RunPeriodsAsync(3);

        Assert.All(first, r => Assert.Equal("run-1", r.SourceSessionId));
        Assert.All(second, r => Assert.Equal("run-2", r.SourceSessionId));
        Assert.Equal(first.Select(r => r.ObservationId), second.Select(r => r.ObservationId));
        Assert.Equal(
            first.Select(r => r.Data.GetProperty("sampleLevel").GetInt32()),
            second.Select(r => r.Data.GetProperty("sampleLevel").GetInt32()));
        Assert.True(second[0].SourceTimestamp > first[^1].SourceTimestamp);
    }

    [Fact]
    public async Task Stop_drains_buffered_reports_then_completes_the_reader()
    {
        await using var harness = await Harness.StartedAsync();
        _ = harness.MoveNext();
        harness.Clock.Advance(TimeSpan.FromSeconds(1));
        harness.Clock.Advance(TimeSpan.FromSeconds(1));

        await harness.Provider.StopAsync(Harness.Token);
        harness.Clock.Advance(TimeSpan.FromSeconds(5));

        var drained = await harness.TakeAsync(4);
        Assert.Equal(["unit-a-1", "unit-a2-1", "unit-a-2", "unit-a2-2"], drained.Select(r => r.ObservationId));
        await harness.AssertCompletedAsync();
        Assert.Equal(4, harness.Provider.Statistics.Emitted);
    }

    [Fact]
    public async Task Release_completes_the_reader_promptly_without_draining()
    {
        await using var harness = await Harness.StartedAsync();
        harness.Clock.Advance(TimeSpan.FromSeconds(1));
        _ = await harness.NextAsync();

        await harness.Provider.ReleaseAsync(Harness.Token);

        await harness.AssertCompletedAsync();
    }

    [Fact]
    public async Task Release_completes_a_reader_waiting_for_a_start()
    {
        await using var harness = new Harness();
        await harness.Provider.InitializeAsync(Harness.Token);
        var pending = harness.MoveNext();
        Assert.False(pending.IsCompleted);

        await harness.Provider.ReleaseAsync(Harness.Token);

        await harness.AssertCompletedAsync();
    }

    [Fact]
    public async Task Reader_opened_before_start_receives_the_first_session()
    {
        await using var harness = new Harness();
        await harness.Provider.InitializeAsync(Harness.Token);
        var pending = harness.MoveNext();

        await harness.Provider.StartAsync(Harness.Token);
        harness.Clock.Advance(TimeSpan.FromSeconds(1));

        var report = await harness.NextAsync();
        Assert.Equal(("run-1", "unit-a-1"), (report.SourceSessionId, report.ObservationId));
        Assert.True(pending.IsCompleted);
    }

    [Fact]
    public async Task A_pending_read_is_cancelled_promptly()
    {
        await using var harness = await Harness.StartedAsync();
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(Harness.Token);
        harness.Open(cancellation.Token);
        harness.Clock.Advance(TimeSpan.FromSeconds(1));
        _ = await harness.TakeAsync(2);
        var pending = harness.MoveNext();
        Assert.False(pending.IsCompleted);

        await cancellation.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending.WaitAsync(Harness.Guard, Harness.Token));
    }

    [Fact]
    public async Task A_read_waiting_for_a_start_is_cancelled_promptly()
    {
        await using var harness = new Harness();
        await harness.Provider.InitializeAsync(Harness.Token);
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(Harness.Token);
        harness.Open(cancellation.Token);
        var pending = harness.MoveNext();

        await cancellation.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending.WaitAsync(Harness.Guard, Harness.Token));
    }

    [Fact]
    public async Task Cancellation_stops_a_reader_even_when_reports_are_buffered()
    {
        await using var harness = await Harness.StartedAsync();
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(Harness.Token);
        harness.Open(cancellation.Token);
        for (var i = 0; i < 5; i++)
        {
            harness.Clock.Advance(TimeSpan.FromSeconds(1));
        }

        _ = await harness.NextAsync();
        await cancellation.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => harness.MoveNext().WaitAsync(Harness.Guard, Harness.Token));
    }

    [Fact]
    public async Task Only_one_reader_is_allowed_at_a_time()
    {
        await using var harness = await Harness.StartedAsync();
        _ = harness.MoveNext();

        await using var second = harness.Provider.ReadAsync(Harness.Token).GetAsyncEnumerator(Harness.Token);

        await Assert.ThrowsAsync<InvalidOperationException>(() => second.MoveNextAsync().AsTask());
    }

    [Fact]
    public async Task A_slow_reader_slows_production_down_without_losing_reports()
    {
        await using var harness = await Harness.StartedAsync(bufferCapacity: 5);

        // Nobody reads for 20 periods: production stops at the buffer limit instead of overwriting or dropping.
        for (var i = 0; i < 20; i++)
        {
            harness.Clock.Advance(TimeSpan.FromSeconds(1));
        }

        var stalled = harness.Provider.Statistics;
        Assert.Equal(5, stalled.Emitted);
        Assert.Equal(35, stalled.Deferred);

        // Reading frees room; production resumes at the next period with no gaps in either entity's sequence.
        var buffered = await harness.TakeAsync(5);
        harness.Clock.Advance(TimeSpan.FromSeconds(1));
        var resumed = await harness.TakeAsync(2);
        var all = buffered.Concat(resumed).ToList();

        Assert.Equal(["unit-a-1", "unit-a2-1", "unit-a-2", "unit-a2-2", "unit-a-3"], buffered.Select(r => r.ObservationId));
        Assert.Equal(["unit-a2-3", "unit-a-4"], resumed.Select(r => r.ObservationId));
        Assert.All(resumed, r => Assert.Equal(Harness.Epoch.AddSeconds(21), r.SourceTimestamp));
        Assert.Equal(7, harness.Provider.Statistics.Emitted);
        Assert.Equal(all.Count, all.Select(r => r.ObservationId).Distinct().Count());
    }

    [Fact]
    public async Task A_paused_reader_keeps_both_entities_progressing_fairly()
    {
        await using var harness = await Harness.StartedAsync(bufferCapacity: 1);
        var reports = new List<IncomingReport>();

        // Room for one report per period: the entity that waited longest is served first.
        for (var i = 0; i < 10; i++)
        {
            harness.Clock.Advance(TimeSpan.FromSeconds(1));
            reports.Add(await harness.NextAsync());
        }

        Assert.Equal(5, reports.Count(r => r.EntityId == "unit-a"));
        Assert.Equal(5, reports.Count(r => r.EntityId == "unit-a2"));
    }

    [Fact]
    public async Task Constructor_rejects_out_of_range_options()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => new SyntheticUavAProvider(new SyntheticUavAOptions { IntervalMs = 0 }));
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            new SyntheticUavAProvider(new SyntheticUavAOptions { IntervalMs = SyntheticUavAOptions.MaxIntervalMs + 1 }));
        Assert.Throws<ArgumentOutOfRangeException>(() => new SyntheticUavAProvider(new SyntheticUavAOptions { BufferCapacity = 0 }));

        await using var provider = new SyntheticUavAProvider(new SyntheticUavAOptions { IntervalMs = 1 }, new FakeTimeProvider());
        Assert.Equal(TimeSpan.FromMilliseconds(1), provider.Period);
    }

    [Fact]
    public async Task Defaults_need_no_dependency_injection()
    {
        await using var provider = new SyntheticUavAProvider();

        Assert.Equal("demo.uav-a", provider.ProviderId);
        Assert.Equal(TimeSpan.FromSeconds(1), provider.Period);
        Assert.Equal(SourceConnectivity.Initializing, Single(provider.Current).Connectivity);
        Assert.Equal(new SyntheticUavAStatistics(0, 0), provider.Statistics);
    }
}
