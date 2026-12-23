using Microsoft.Extensions.Time.Testing;
using Moav.Provider.Abstractions;

namespace Moav.Provider.SyntheticUavA.Tests;

/// <summary>
/// Production faults: the provider's fault state is committed before the reader sees the fault, and a throwing
/// <see cref="IProviderHealth.HealthChanged"/> subscriber is contained on every notification path.
/// </summary>
public sealed class HealthIsolationTests
{
    [Fact]
    public async Task First_timer_failure_reaches_the_starter_and_allows_retry()
    {
        var clock = new FailingTimerTimeProvider(new FakeTimeProvider(Harness.Epoch)) { FailTimerCreation = true };
        await using var provider = new SyntheticUavAProvider(new SyntheticUavAOptions { Seed = 7 }, clock);
        await provider.InitializeAsync(Harness.Token);

        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => provider.StartAsync(Harness.Token));
        Assert.Equal("Timer creation failed.", error.Message);
        Assert.Null(provider.CurrentSessionId);
        Assert.Equal(SourceConnectivity.Faulted, Assert.Single(provider.Current.Sources).Connectivity);

        clock.FailTimerCreation = false;
        await provider.StartAsync(Harness.Token);
        clock.Inner.Advance(provider.Period);
        Assert.Equal(2, provider.Statistics.Emitted);
    }

    [Fact]
    public async Task A_restart_right_after_the_reader_observes_a_fault_gets_a_session_that_keeps_running()
    {
        // Review regression: the reader observes the fault, and the caller restarts at once without waiting for any health
        // event. The restart must find the provider stopped and start a new session that the delayed fault notification
        // cannot stop. Repeated because, with the fault state committed late, the outcome depends on thread-pool timing.
        for (var iteration = 0; iteration < 20; iteration++)
        {
            var clock = new FailingTimerTimeProvider(new FakeTimeProvider(Harness.Epoch));
            await using var provider = new SyntheticUavAProvider(new SyntheticUavAOptions { Seed = 7 }, clock);
            var events = new List<string?>();
            var restartPublished = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            provider.HealthChanged += (_, snapshot) =>
            {
                lock (events)
                {
                    events.Add(Assert.Single(snapshot.Sources).ReasonCode);
                    if (events.Count(e => e == "started") == 2)
                    {
                        restartPublished.TrySetResult();
                    }
                }
            };
            await provider.InitializeAsync(Harness.Token);
            await provider.StartAsync(Harness.Token);
            var faultedSession = provider.CurrentSessionId;

            // The reader is never left waiting across the fault, so it observes the fault synchronously on this thread,
            // racing only the thread-pool fault notification.
            await using (var faulted = provider.ReadAsync(Harness.Token).GetAsyncEnumerator(Harness.Token))
            {
                clock.Inner.Advance(TimeSpan.FromSeconds(1)); // Slot 1.
                Assert.True(await faulted.MoveNextAsync());
                Assert.True(await faulted.MoveNextAsync());
                clock.FailTimerCreation = true;
                clock.Inner.Advance(TimeSpan.FromSeconds(1)); // Slot 2; arming slot 3 throws and faults the session.
                Assert.True(await faulted.MoveNextAsync());
                Assert.True(await faulted.MoveNextAsync());
                var failure = await Assert.ThrowsAsync<InvalidOperationException>(async () => await faulted.MoveNextAsync());
                Assert.Equal("Timer creation failed.", failure.Message);
            }

            // Immediately: no wait for the fault's health event.
            clock.FailTimerCreation = false;
            await provider.StartAsync(Harness.Token);
            var restartedSession = provider.CurrentSessionId;
            Assert.NotNull(restartedSession);
            Assert.NotEqual(faultedSession, restartedSession);

            // The delayed fault notification has run once the restart's health event is published after it.
            await restartPublished.Task.WaitAsync(Harness.Guard, Harness.Token);
            Assert.Equal(["initialized", "started", "generator-fault", "started"], events);

            await using var reader = provider.ReadAsync(Harness.Token).GetAsyncEnumerator(Harness.Token);
            var next = reader.MoveNextAsync().AsTask();
            clock.Inner.Advance(TimeSpan.FromSeconds(1)); // Slot 1 of the new session.
            Assert.True(await next.WaitAsync(Harness.Guard, Harness.Token));
            Assert.Equal((restartedSession, "unit-a-1"), (reader.Current.SourceSessionId, reader.Current.ObservationId));
            Assert.Equal(restartedSession, provider.CurrentSessionId);
            var health = Assert.Single(provider.Current.Sources);
            Assert.Equal((SourceConnectivity.Connected, SourceActivity.Active), (health.Connectivity, health.Activity));
        }
    }

    [Fact]
    public async Task A_subscriber_throwing_on_the_fault_transition_cannot_stop_others_or_escape_the_thread_pool()
    {
        // The fault is real: production fails when it arms the timer for slot 2, and the provider is notified from a
        // thread-pool work item. An exception escaping that work item would terminate the test host process.
        var clock = new FailingTimerTimeProvider(new FakeTimeProvider(Harness.Epoch));
        await using var provider = new SyntheticUavAProvider(new SyntheticUavAOptions { Seed = 7 }, clock);
        await provider.InitializeAsync(Harness.Token);
        await provider.StartAsync(Harness.Token);

        var thrown = new InvalidOperationException("Subscriber failure.");
        var secondReceived = new TaskCompletionSource<SourceHealth>(TaskCreationOptions.RunContinuationsAsynchronously);
        provider.HealthChanged += (_, snapshot) =>
        {
            if (Assert.Single(snapshot.Sources).Connectivity == SourceConnectivity.Faulted)
            {
                throw thrown;
            }
        };
        provider.HealthChanged += (_, snapshot) =>
        {
            var health = Assert.Single(snapshot.Sources);
            if (health.Connectivity == SourceConnectivity.Faulted)
            {
                secondReceived.TrySetResult(health);
            }
        };

        clock.FailTimerCreation = true;
        clock.Inner.Advance(TimeSpan.FromSeconds(1)); // Slot 1 is produced; arming slot 2 throws and faults the session.

        var received = await secondReceived.Task.WaitAsync(Harness.Guard, Harness.Token);
        Assert.Equal((SourceConnectivity.Faulted, "generator-fault"), (received.Connectivity, received.ReasonCode));
        var current = Assert.Single(provider.Current.Sources);
        Assert.Equal((SourceConnectivity.Faulted, "generator-fault"), (current.Connectivity, current.ReasonCode));
        Assert.Equal(1, provider.Statistics.HealthHandlerFailures);
        Assert.Same(thrown, provider.LastHealthHandlerFailure);

        // The provider stays usable: a restart produces again.
        clock.FailTimerCreation = false;
        await provider.StartAsync(Harness.Token);
        clock.Inner.Advance(TimeSpan.FromSeconds(1));
        Assert.Equal(4, provider.Statistics.Emitted);
        Assert.Equal(SourceConnectivity.Connected, Assert.Single(provider.Current.Sources).Connectivity);
    }

    [Fact]
    public async Task A_subscriber_throwing_on_a_lifecycle_transition_does_not_fail_the_lifecycle_call()
    {
        await using var harness = new Harness();
        var provider = harness.Provider;
        await provider.InitializeAsync(Harness.Token);
        var received = new List<string?>();
        provider.HealthChanged += (_, _) => throw new InvalidOperationException("Subscriber failure.");
        provider.HealthChanged += (_, snapshot) => received.Add(Assert.Single(snapshot.Sources).ReasonCode);

        await provider.StartAsync(Harness.Token);
        await provider.StopAsync(Harness.Token);
        await provider.StartAsync(Harness.Token);

        Assert.Equal(["started", "stopped", "started"], received);
        Assert.Equal(3, provider.Statistics.HealthHandlerFailures);
        Assert.NotNull(provider.CurrentSessionId);
    }

    /// <summary>Delegates to <see cref="Inner"/>; <c>CreateTimer</c> throws while <see cref="FailTimerCreation"/> is set.</summary>
    private sealed class FailingTimerTimeProvider(FakeTimeProvider inner) : TimeProvider
    {
        public FakeTimeProvider Inner { get; } = inner;

        public bool FailTimerCreation { get; set; }

        public override DateTimeOffset GetUtcNow() => Inner.GetUtcNow();

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period) =>
            FailTimerCreation
                ? throw new InvalidOperationException("Timer creation failed.")
                : Inner.CreateTimer(callback, state, dueTime, period);
    }
}
