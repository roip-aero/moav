using System.Diagnostics;
using Microsoft.AspNetCore.SignalR;
using Microsoft.AspNetCore.SignalR.Client;
using Moav.Contracts.Errors;
using Moav.Contracts.Identity;
using Moav.Contracts.Subscriptions;
using Moav.Gateway.Hubs;
using Moav.Provider.Abstractions;

namespace Moav.Gateway.Tests;

/// <summary>
/// Races between delivery, cleanup, admission and shutdown, made deterministic with the dispatcher's internal send and
/// admission hooks and a scripted provider.
/// </summary>
public sealed class DispatcherRaceTests
{
    private const string ProviderA = "demo.uav-a";
    private static readonly StreamKey LevelA = new(ProviderA, "unit-a", "a.level");
    private static readonly string[] AllSignalsA = ["a.level", "a.reading-x", "a.available", "a.phase"];

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Faulted_provider_rejects_new_subscriptions_even_with_cached_data()
    {
        await using var factory = new ScriptedGatewayFactory(new ScriptedProvider(Fixtures.Catalog()));
        await factory.WaitUntilReadyAsync();
        await using var connection = factory.CreateHubConnection();
        await connection.StartAsync(Ct);
        await factory.Provider.StopAsync(Ct);
        await Eventually.TrueAsync(() => factory.Runtime.Status.Status == Runtime.RuntimeStatus.Faulted, "pump fault");

        var error = await Assert.ThrowsAsync<HubException>(() => SubscribeAsync(connection, new SubscribeSignalsRequest("fault", [LevelA])));
        Assert.Contains(ErrorCodes.ProviderUnavailable + ":", error.Message, StringComparison.Ordinal);
        Assert.Equal(0, factory.Runtime.Data!.Live.SubscriptionCount);
    }

    [Theory]
    [InlineData(HubNames.SubscriptionAck)]
    [InlineData(HubNames.Snapshot)]
    [InlineData(HubNames.SnapshotComplete)]
    public async Task Shutdown_cancels_and_awaits_initialization(string blockedEvent)
    {
        await using var factory = new ScriptedGatewayFactory(new ScriptedProvider(Fixtures.Catalog()));
        await factory.WaitUntilReadyAsync();
        var dispatcher = factory.Dispatcher;
        dispatcher.Connect("pending", () => { });
        var client = new BlockingClient(blockedEvent);
        var subscribe = dispatcher.SubscribeAsync("pending", new SubscribeSignalsRequest("init", [LevelA]), client, Ct);
        var token = await client.Entered.Task.WaitAsync(ProviderGatewayFactory.HangGuard, Ct);

        dispatcher.BeginShutdown();
        var close = dispatcher.CloseAllAsync(Ct);
        try
        {
            Assert.True(token.IsCancellationRequested);
            Assert.False(close.IsCompleted);
        }
        finally
        {
            client.Resume.SetResult();
        }

        await close.WaitAsync(ProviderGatewayFactory.HangGuard, Ct);
        var error = await Assert.ThrowsAsync<HubException>(() => subscribe);
        Assert.StartsWith(ErrorCodes.ProviderUnavailable + ":", error.Message, StringComparison.Ordinal);
        Assert.Equal(0, dispatcher.ActiveDeliveryLoops);
    }

    private sealed class BlockingClient(string blockedEvent) : IClientProxy
    {
        public TaskCompletionSource<CancellationToken> Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public TaskCompletionSource Resume { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public async Task SendCoreAsync(string method, object?[] args, CancellationToken cancellationToken)
        {
            if (method == blockedEvent)
            {
                Entered.SetResult(cancellationToken);
                await Resume.Task;
                cancellationToken.ThrowIfCancellationRequested();
            }
        }
    }

    [Theory]
    [InlineData(HubNames.SignalBatch, "8")]
    [InlineData(HubNames.DeliveryGap, "2")]
    public async Task Failed_delivery_disconnects_the_client_and_releases_all_registrations(string failedEvent, string capacity)
    {
        await using var factory = new ScriptedGatewayFactory(new ScriptedProvider(Fixtures.Catalog()), new() { ["Ingestion:SubscriptionQueueCapacity"] = capacity });
        await factory.WaitUntilReadyAsync();
        await using var connection = factory.CreateHubConnection();
        await connection.StartAsync(Ct);
        var attempted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        factory.Dispatcher.SendHookForTests = (eventName, _) =>
        {
            if (eventName == failedEvent)
            {
                attempted.TrySetResult();
                throw new IOException("Synthetic send failure");
            }

            return Task.CompletedTask;
        };

        var streams = AllSignalsA.Select(id => new StreamKey(ProviderA, "unit-a", id)).ToList();
        Assert.True((await SubscribeAsync(connection, new SubscribeSignalsRequest("failed", streams, DeliveryMode.EveryObservation, IncludeSnapshot: false))).Accepted);
        factory.Provider.Emit(Fixtures.Report("valid-unit-a-1"));
        await attempted.Task.WaitAsync(ProviderGatewayFactory.HangGuard, Ct);

        var live = factory.Runtime.Data!.Live;
        await Eventually.TrueAsync(() => connection.State == HubConnectionState.Disconnected &&
            factory.Dispatcher.ConnectionCount == 0 && factory.Dispatcher.ActiveDeliveryLoops == 0 &&
            live.SubscriptionCount == 0 && live.InterestedStreamCount == 0, "disconnect and cleanup after a failed send");
    }

    [Fact]
    public async Task Stale_gap_cleanup_never_removes_a_replacement_that_reuses_the_id()
    {
        await using var factory = new ScriptedGatewayFactory(new ScriptedProvider(Fixtures.Catalog()), new() { ["Ingestion:SubscriptionQueueCapacity"] = "2" });
        await factory.WaitUntilReadyAsync();
        await using var connection = factory.CreateHubConnection();
        var recorder = new HubRecorder(connection);
        await connection.StartAsync(Ct);

        var gapReached = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseGap = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        factory.Dispatcher.SendHookForTests = async (eventName, _) =>
        {
            if (eventName == HubNames.DeliveryGap && gapReached.TrySetResult())
            {
                await releaseGap.Task.ConfigureAwait(false);
            }
        };

        var streams = AllSignalsA.Select(id => new StreamKey(ProviderA, "unit-a", id)).ToList();
        Assert.True((await SubscribeAsync(connection, new SubscribeSignalsRequest("g", streams, DeliveryMode.EveryObservation, IncludeSnapshot: false))).Accepted);
        await recorder.NextAsync<SubscriptionAck>("g");

        // Four observations for a queue of two: the old loop reaches its gap send and is held there.
        factory.Provider.Emit(Fixtures.Report("valid-unit-a-1"));
        await gapReached.Task.WaitAsync(ProviderGatewayFactory.HangGuard, Ct);

        // Meanwhile the client unsubscribes and reuses the ID.
        Assert.True(await connection.InvokeAsync<bool>(HubNames.Unsubscribe, "g", Ct));
        var replacement = await SubscribeAsync(connection, new SubscribeSignalsRequest("g", [LevelA], DeliveryMode.EveryObservation, IncludeSnapshot: false));
        Assert.True(replacement.Accepted);
        await recorder.NextAsync<SubscriptionAck>("g");

        // The old loop now finishes its gap path, including its cleanup.
        releaseGap.SetResult();
        var live = factory.Runtime.Data!.Live;
        await Eventually.TrueAsync(() => factory.Dispatcher.ActiveDeliveryLoops == 1, "the stale loop to end");
        Assert.Equal(1, live.SubscriptionCount);
        Assert.Equal(1, live.InterestedStreamCount);

        // The replacement still delivers, and the stale loop sent nothing for the released subscription.
        factory.Provider.Emit(Later(Fixtures.Report("valid-unit-a-1"), "after-reuse"));
        var batch = await recorder.NextAsync<SignalBatch>("g");
        Assert.Equal(replacement.Revision, batch.SubscriptionRevision);
        Assert.Equal(1, batch.BatchSequence);
        Assert.Equal("a.level", Assert.Single(batch.Observations).SignalId);

        Assert.True(await connection.InvokeAsync<bool>(HubNames.Unsubscribe, "g", Ct));
        await Eventually.TrueAsync(() => live.SubscriptionCount == 0 && factory.Dispatcher.ActiveDeliveryLoops == 0, "the replacement to be released");
    }

    [Fact]
    public async Task Subscribe_paused_at_admission_is_refused_after_shutdown_closed_admission()
    {
        await using var factory = new ScriptedGatewayFactory(new ScriptedProvider(Fixtures.Catalog()));
        await factory.WaitUntilReadyAsync();
        await using var connection = factory.CreateHubConnection();
        await connection.StartAsync(Ct);

        var admitted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var resume = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        factory.Dispatcher.AdmissionHookForTests = async () =>
        {
            admitted.TrySetResult();
            await resume.Task.ConfigureAwait(false);
        };

        // The request passed the early checks before shutdown began ...
        var subscribe = SubscribeAsync(connection, new SubscribeSignalsRequest("late", [LevelA], DeliveryMode.EveryObservation));
        await admitted.Task.WaitAsync(ProviderGatewayFactory.HangGuard, Ct);

        // ... shutdown closes admission and releases everything ...
        await factory.Dispatcher.CloseAllAsync(Ct);
        resume.SetResult();

        // ... and the re-check under the connection lock refuses it.
        var error = await Assert.ThrowsAsync<HubException>(() => subscribe);
        Assert.Contains(ErrorCodes.ProviderUnavailable + ":", error.Message, StringComparison.Ordinal);
        factory.Dispatcher.AdmissionHookForTests = null;
        var again = await Assert.ThrowsAsync<HubException>(() => SubscribeAsync(connection, new SubscribeSignalsRequest("again", [LevelA])));
        Assert.Contains(ErrorCodes.ProviderUnavailable + ":", again.Message, StringComparison.Ordinal);

        var live = factory.Runtime.Data!.Live;
        Assert.Equal(0, live.SubscriptionCount);
        Assert.Equal(0, live.InterestedStreamCount);
        Assert.Equal(0, factory.Dispatcher.ActiveDeliveryLoops);
    }

    [Fact]
    public async Task Concurrent_subscribes_and_shutdown_end_with_zero_registrations_and_zero_loops()
    {
        await using var factory = new ScriptedGatewayFactory(new ScriptedProvider(Fixtures.Catalog()));
        await factory.WaitUntilReadyAsync();
        var connections = new List<HubConnection>();
        try
        {
            for (var i = 0; i < 8; i++)
            {
                var connection = factory.CreateHubConnection();
                connections.Add(connection);
                await connection.StartAsync(Ct);
            }

            using var start = new SemaphoreSlim(0);
            var subscribers = connections.Select((connection, index) => Task.Run(async () =>
            {
                await start.WaitAsync(Ct);
                for (var n = 0; n < 10; n++)
                {
                    try
                    {
                        await SubscribeAsync(connection, new SubscribeSignalsRequest($"s{index}-{n}", [LevelA], DeliveryMode.EveryObservation));
                    }
                    catch (HubException ex) when (ex.Message.Contains(ErrorCodes.ProviderUnavailable + ":", StringComparison.Ordinal))
                    {
                        // Refused after shutdown closed admission.
                    }
                }
            }, Ct)).ToList();

            start.Release(connections.Count);
            await Task.Delay(TimeSpan.FromMilliseconds(5), Ct);
            await factory.Dispatcher.CloseAllAsync(Ct);
            await Task.WhenAll(subscribers).WaitAsync(ProviderGatewayFactory.HangGuard, Ct);

            var live = factory.Runtime.Data!.Live;
            await Eventually.TrueAsync(
                () => live.SubscriptionCount == 0 && live.InterestedStreamCount == 0 && factory.Dispatcher.ActiveDeliveryLoops == 0,
                "every registration and loop to be gone after shutdown");
        }
        finally
        {
            foreach (var connection in connections)
            {
                await connection.DisposeAsync();
            }
        }
    }

    [Fact]
    public async Task A_report_committed_while_the_snapshot_is_in_flight_arrives_once_in_a_batch_after_snapshot_complete()
    {
        await using var factory = new ScriptedGatewayFactory(new ScriptedProvider(Fixtures.Catalog()));
        await factory.WaitUntilReadyAsync();
        var processor = factory.Runtime.Data!.Processor;
        factory.Provider.Emit(Fixtures.Report("valid-unit-a-1"));
        await Eventually.TrueAsync(() => processor.Counters.Accepted == 1, "the first report to be processed");

        await using var connection = factory.CreateHubConnection();
        var recorder = new HubRecorder(connection);
        await connection.StartAsync(Ct);

        // Pause after the boundary is captured: just before the first Snapshot chunk is sent.
        var snapshotReached = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseSnapshot = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        factory.Dispatcher.SendHookForTests = async (eventName, _) =>
        {
            if (eventName == HubNames.Snapshot && snapshotReached.TrySetResult())
            {
                await releaseSnapshot.Task.ConfigureAwait(false);
            }
        };

        var subscribe = SubscribeAsync(connection, new SubscribeSignalsRequest("race", [LevelA], DeliveryMode.EveryObservation, IncludeSnapshot: true));
        await snapshotReached.Task.WaitAsync(ProviderGatewayFactory.HangGuard, Ct);

        var racing = Later(Fixtures.Report("valid-unit-a-1"), "during-snapshot");
        factory.Provider.Emit(racing);
        await Eventually.TrueAsync(() => processor.Counters.Accepted == 2, "the racing report to be committed");
        releaseSnapshot.SetResult();
        Assert.True((await subscribe).Accepted);

        Assert.IsType<SubscriptionAck>(await recorder.NextAnyAsync("race"));
        var chunk = Assert.IsType<SnapshotChunk>(await recorder.NextAnyAsync("race"));
        var state = Assert.Single(chunk.States);
        Assert.True(state.Latest!.IngestionSequence <= chunk.BoundarySequence);
        var complete = Assert.IsType<SnapshotComplete>(await recorder.NextAnyAsync("race"));
        Assert.Equal(chunk.BoundarySequence, complete.BoundarySequence);

        var batch = Assert.IsType<SignalBatch>(await recorder.NextAnyAsync("race"));
        var observation = Assert.Single(batch.Observations);
        Assert.Equal(racing.SourceTimestamp, observation.SourceTimestamp);
        Assert.True(observation.IngestionSequence > complete.BoundarySequence);
        Assert.NotEqual(state.Latest.ObservationRef, observation.ObservationRef);

        // Exactly once: nothing else follows.
        await Task.Delay(TimeSpan.FromMilliseconds(200), Ct);
        Assert.False(recorder.HasPending("race"));
    }

    [Fact]
    public async Task Overflow_during_snapshot_initialization_reports_every_undelivered_observation_and_admits_nothing_after()
    {
        // A queue larger than one batch: 151 reports x 4 signals = 604 observations for a queue of 600.
        await using var factory = new ScriptedGatewayFactory(new ScriptedProvider(Fixtures.Catalog()), new() { ["Ingestion:SubscriptionQueueCapacity"] = "600" });
        await factory.WaitUntilReadyAsync();
        await using var connection = factory.CreateHubConnection();
        var recorder = new HubRecorder(connection);
        await connection.StartAsync(Ct);
        var processor = factory.Runtime.Data!.Processor;

        var snapshotReached = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseSnapshot = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        factory.Dispatcher.SendHookForTests = async (eventName, _) =>
        {
            if (eventName == HubNames.Snapshot && snapshotReached.TrySetResult())
            {
                await releaseSnapshot.Task.ConfigureAwait(false);
            }
        };

        var streams = AllSignalsA.Select(id => new StreamKey(ProviderA, "unit-a", id)).ToList();
        var subscribe = SubscribeAsync(connection, new SubscribeSignalsRequest("big", streams, DeliveryMode.EveryObservation, IncludeSnapshot: true));
        await snapshotReached.Task.WaitAsync(ProviderGatewayFactory.HangGuard, Ct);

        const int reports = 151;
        var template = Fixtures.Report("valid-unit-a-1");
        for (var i = 0; i < reports; i++)
        {
            factory.Provider.Emit(At(template, i, $"burst-{i}"));
        }

        await Eventually.TrueAsync(() => processor.Counters.Accepted == reports, "the burst to be committed");
        releaseSnapshot.SetResult();
        Assert.True((await subscribe).Accepted);

        Assert.IsType<SubscriptionAck>(await recorder.NextAnyAsync("big"));
        Assert.IsType<SnapshotChunk>(await recorder.NextAnyAsync("big"));
        Assert.IsType<SnapshotComplete>(await recorder.NextAnyAsync("big"));
        var gap = Assert.IsType<DeliveryGap>(await recorder.NextAnyAsync("big"));
        Assert.Equal(0, gap.AfterBatchSequence);
        Assert.Equal(reports * AllSignalsA.Length, gap.Lost);   // 4 dropped + 500 drained + 100 still queued at the seal
        Assert.Equal(SubscriptionDispatcher.QueueOverflowReason, gap.Reason);
        Assert.True(gap.Closed);

        // Nothing is admitted or sent after the seal.
        factory.Provider.Emit(At(template, reports, "after-seal"));
        await Eventually.TrueAsync(() => processor.Counters.Accepted == reports + 1, "the next report to be processed");
        var live = factory.Runtime.Data!.Live;
        await Eventually.TrueAsync(() => live.SubscriptionCount == 0 && factory.Dispatcher.ActiveDeliveryLoops == 0, "the subscription to close");
        await Task.Delay(TimeSpan.FromMilliseconds(100), Ct);
        Assert.False(recorder.HasPending("big"));
    }

    [Fact]
    public async Task Latest_mode_delivers_at_once_when_the_observation_waited_out_its_interval_during_the_snapshot()
    {
        const int intervalMs = 3_000;
        await using var factory = new ScriptedGatewayFactory(new ScriptedProvider(Fixtures.Catalog()));
        await factory.WaitUntilReadyAsync();
        await using var connection = factory.CreateHubConnection();
        var recorder = new HubRecorder(connection);
        await connection.StartAsync(Ct);
        var processor = factory.Runtime.Data!.Processor;

        var snapshotReached = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseSnapshot = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        factory.Dispatcher.SendHookForTests = async (eventName, _) =>
        {
            if (eventName == HubNames.Snapshot && snapshotReached.TrySetResult())
            {
                await releaseSnapshot.Task.ConfigureAwait(false);
            }
        };

        var subscribe = SubscribeAsync(connection, new SubscribeSignalsRequest("latest", [LevelA], DeliveryMode.Latest, intervalMs, IncludeSnapshot: true));
        await snapshotReached.Task.WaitAsync(ProviderGatewayFactory.HangGuard, Ct);
        factory.Provider.Emit(Fixtures.Report("valid-unit-a-1"));
        await Eventually.TrueAsync(() => processor.Counters.Accepted == 1, "the report to be committed");

        // The observation waits out its whole interval while the snapshot is held.
        await Task.Delay(TimeSpan.FromMilliseconds(intervalMs + 200), Ct);
        var released = Stopwatch.StartNew();
        releaseSnapshot.SetResult();
        Assert.True((await subscribe).Accepted);
        await recorder.NextAsync<SubscriptionAck>("latest");
        await recorder.NextAsync<SnapshotChunk>("latest");
        await recorder.NextAsync<SnapshotComplete>("latest");
        var batch = await recorder.NextAsync<SignalBatch>("latest");

        // Overdue: delivered at once, not after a fresh interval.
        Assert.True(released.Elapsed < TimeSpan.FromMilliseconds(intervalMs / 2), $"Batch arrived {released.Elapsed} after the snapshot.");
        Assert.Equal("a.level", Assert.Single(batch.Observations).SignalId);
    }

    private static IncomingReport At(IncomingReport report, int offsetMs, string observationId) =>
        new(report.ProviderId, report.EntityId, report.ReportId, report.SchemaVersion, report.Data,
            report.SourceTimestamp?.AddMilliseconds(offsetMs), report.SourceSessionId, observationId);

    private static IncomingReport Later(IncomingReport report, string observationId) =>
        new(report.ProviderId, report.EntityId, report.ReportId, report.SchemaVersion, report.Data,
            report.SourceTimestamp?.AddSeconds(10), report.SourceSessionId, observationId);

    private static Task<SubscriptionAck> SubscribeAsync(HubConnection connection, SubscribeSignalsRequest request) =>
        connection.InvokeAsync<SubscriptionAck>(HubNames.SubscribeSignals, request, Ct).WaitAsync(ProviderGatewayFactory.HangGuard, Ct);
}
