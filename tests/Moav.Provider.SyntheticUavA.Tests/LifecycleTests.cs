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
        var sessionId = provider.CurrentSessionId;
        await provider.StartAsync(Harness.Token);
        Assert.NotNull(sessionId);
        Assert.Equal(sessionId, provider.CurrentSessionId);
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
        var firstSession = harness.Provider.CurrentSessionId;
        var first = await harness.RunPeriodsAsync(3);
        await harness.Provider.StopAsync(Harness.Token);
        await harness.AssertCompletedAsync();

        await harness.Provider.StartAsync(Harness.Token);
        var secondSession = harness.Provider.CurrentSessionId;
        harness.Open();
        var second = await harness.RunPeriodsAsync(3);

        Assert.NotEqual(firstSession, secondSession);
        Assert.All(first, r => Assert.Equal(firstSession, r.SourceSessionId));
        Assert.All(second, r => Assert.Equal(secondSession, r.SourceSessionId));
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

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public async Task Release_after_stop_abandons_reports_the_reader_has_not_drained(bool dispose, bool restartFirst)
    {
        await using var harness = await Harness.StartedAsync();
        _ = harness.MoveNext(); // Attach the reader to this session.
        harness.Clock.Advance(TimeSpan.FromSeconds(1));
        harness.Clock.Advance(TimeSpan.FromSeconds(1));
        var first = await harness.NextAsync();

        await harness.Provider.StopAsync(Harness.Token);
        if (restartFirst)
        {
            // The reader stays on the stopped session; a newer session must not keep it alive either.
            await harness.Provider.StartAsync(Harness.Token);
            harness.Clock.Advance(TimeSpan.FromSeconds(1));
            await harness.Provider.StopAsync(Harness.Token);
        }

        if (dispose)
        {
            await harness.Provider.DisposeAsync();
        }
        else
        {
            await harness.Provider.ReleaseAsync(Harness.Token);
        }

        // Three reports of the first session were still buffered: none of them may be yielded after release.
        Assert.Equal("unit-a-1", first.ObservationId);
        await harness.AssertCompletedAsync();
        Assert.Equal(restartFirst ? 6 : 4, harness.Provider.Statistics.Emitted);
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
        Assert.Equal((harness.Provider.CurrentSessionId, "unit-a-1"), (report.SourceSessionId, report.ObservationId));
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
    public async Task A_slow_reader_delays_production_but_receives_every_slot_without_gaps()
    {
        await using var harness = await Harness.StartedAsync(bufferCapacity: 5);

        // Nobody reads for 20 periods: production fills the buffer and then waits for room instead of skipping or dropping.
        for (var i = 0; i < 20; i++)
        {
            harness.Clock.Advance(TimeSpan.FromSeconds(1));
        }

        Assert.Equal(new SyntheticUavAStatistics(Emitted: 5, BackpressureWaits: 1, HealthHandlerFailures: 0), harness.Provider.Statistics);

        // Reading frees room; production catches up slot by slot (source time lagging the clock) until every due slot is read.
        var caughtUp = await harness.TakeAsync(40);
        harness.Clock.Advance(TimeSpan.FromSeconds(1));
        var next = await harness.TakeAsync(2);

        Assert.Equal(Harness.SlotOrder(1, 20), caughtUp.Select(Harness.Slot));
        Assert.Equal(Harness.SlotOrder(21, 1), next.Select(Harness.Slot));
    }

    [Fact]
    public async Task A_reader_taking_one_report_per_period_still_gets_every_slot_in_order()
    {
        await using var harness = await Harness.StartedAsync(bufferCapacity: 1);
        var reports = new List<IncomingReport>();

        // Room for one report at a time and one read per period: production falls behind the clock but skips nothing.
        for (var i = 0; i < 10; i++)
        {
            harness.Clock.Advance(TimeSpan.FromSeconds(1));
            reports.Add(await harness.NextAsync());
        }

        Assert.Equal(Harness.SlotOrder(1, 5), reports.Select(Harness.Slot));
    }

    [Fact]
    public async Task Backpressure_with_a_pending_reader_yields_the_fixed_slot_order_on_every_run()
    {
        // Review regression: capacity 1, MoveNextAsync outstanding, time advanced twice without awaiting the first read. The
        // reader consumes on the thread pool while production runs, so the interleaving differs between runs; the sequence
        // must not.
        var runs = new List<List<string>>();
        for (var run = 0; run < 5; run++)
        {
            await using var harness = await Harness.StartedAsync(seed: 9, bufferCapacity: 1);
            var pending = harness.MoveNext();
            harness.Clock.Advance(TimeSpan.FromSeconds(1));
            harness.Clock.Advance(TimeSpan.FromSeconds(1));

            var reports = await harness.TakeAsync(4);
            Assert.Equal(Harness.SlotOrder(1, 2), reports.Select(Harness.Slot));
            Assert.True(pending.IsCompleted);

            // Slot 3 is not due yet; it follows once it is.
            harness.Clock.Advance(TimeSpan.FromSeconds(1));
            reports.AddRange(await harness.TakeAsync(2));
            Assert.Equal(Harness.SlotOrder(1, 3), reports.Select(Harness.Slot));
            runs.Add([.. reports.Select(Harness.Describe)]);
        }

        Assert.All(runs, r => Assert.Equal(runs[0], r));
    }

    [Fact]
    public async Task A_health_handler_that_stops_on_start_cannot_strand_a_waiting_reader()
    {
        // Review regression: a reader waits for a start, and a HealthChanged handler stops the provider as soon as it sees
        // Active. The waiting reader must resolve, and a later restart must serve new readers.
        await using var harness = new Harness();
        var provider = harness.Provider;
        await provider.InitializeAsync(Harness.Token);
        var waiting = harness.MoveNext();
        Assert.False(waiting.IsCompleted);

        var events = new List<string?>();
        var stopOnActive = true;
        provider.HealthChanged += (_, snapshot) =>
        {
            var health = Single(snapshot);
            events.Add(health.ReasonCode);
            if (stopOnActive && health.Activity == SourceActivity.Active)
            {
                stopOnActive = false;
                Assert.True(provider.StopAsync(Harness.Token).IsCompletedSuccessfully);
            }
        };

        await provider.StartAsync(Harness.Token);

        // The original reader received the session that was stopped right away, so it completes with nothing to drain.
        await harness.AssertCompletedAsync();
        Assert.Null(provider.CurrentSessionId);
        Assert.Equal(["started", "stopped"], events);
        Assert.Equal(SourceConnectivity.Stopped, Single(provider.Current).Connectivity);

        await provider.StartAsync(Harness.Token);
        harness.Open();
        harness.Clock.Advance(TimeSpan.FromSeconds(1));
        var report = await harness.NextAsync();

        Assert.Equal((provider.CurrentSessionId, "unit-a-1"), (report.SourceSessionId, report.ObservationId));
        Assert.Equal(["started", "stopped", "started"], events);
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
        Assert.Equal(new SyntheticUavAStatistics(0, 0, 0), provider.Statistics);
    }
}
