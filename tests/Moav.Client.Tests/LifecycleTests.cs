using System.Net;
using System.Text.Json;
using Microsoft.Extensions.Time.Testing;
using Moav.Contracts.Errors;
using Moav.Contracts.History;
using Moav.Contracts.Identity;
using Moav.Contracts.Serialization;
using Moav.Contracts.Subscriptions;

namespace Moav.Client.Tests;

/// <summary>Connection sharing, release and leak checks, each on its own gateway so registry counts are exact.</summary>
public sealed class LifecycleTests : IAsyncLifetime
{
    private const string ProviderA = "demo.uav-a";
    private static readonly StreamKey LevelA = new(ProviderA, "unit-a", "a.level");
    private static readonly StreamKey ReadingA2 = new(ProviderA, "unit-a2", "a.reading-x");

    private readonly KestrelGateway gateway = new();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private GatewayProbe Probe => gateway.Probe;

    public ValueTask InitializeAsync() => gateway.InitializeAsync();

    public async ValueTask DisposeAsync() => await gateway.DisposeAsync();

    [Fact]
    public async Task Concurrent_connect_calls_share_one_connection_and_connect_is_idempotent()
    {
        await using var client = gateway.CreateSdkClient();

        var attempts = Enumerable.Range(0, 8).Select(_ => Task.Run(() => client.ConnectAsync(Ct), Ct)).ToList();
        await Task.WhenAll(attempts).WaitAsync(KestrelGateway.HangGuard, Ct);
        await client.ConnectAsync(Ct);

        Assert.Equal(ConnectionStatus.Connected, client.Status);
        await Eventually.TrueAsync(() => Probe.ConnectionCount == 1, "one hub connection");
        await using var subscription = await client.SubscribeSignalsAsync([LevelA], null, Ct);
        Assert.Equal(1, Probe.ConnectionCount);
    }

    [Fact]
    public async Task Disposing_or_unsubscribing_handles_releases_every_gateway_registration()
    {
        await using var client = gateway.CreateSdkClient();
        await client.ConnectAsync(Ct);
        var one = await client.SubscribeSignalsAsync([LevelA], new SignalSubscriptionOptions { Delivery = DeliveryMode.EveryObservation }, Ct);
        var two = await client.SubscribeSignalsAsync([ReadingA2, LevelA], null, Ct);

        Assert.Equal(2, Probe.SubscriptionCount);
        Assert.Equal(2, Probe.InterestedStreamCount);
        await Eventually.TrueAsync(() => Probe.ActiveDeliveryLoops == 2, "two delivery loops");

        await one.DisposeAsync();
        await one.DisposeAsync();
        Assert.Equal(SubscriptionStatus.Closed, one.Status);
        Assert.Equal(1, Probe.SubscriptionCount);
        await Eventually.TrueAsync(() => Probe.ActiveDeliveryLoops == 1, "the released loop to end");

        await client.UnsubscribeAsync(two, Ct);
        await client.UnsubscribeAsync(two, Ct);
        Assert.Equal(SubscriptionStatus.Closed, two.Status);
        await two.Completion.WaitAsync(KestrelGateway.HangGuard, Ct);
        await Eventually.TrueAsync(
            () => Probe.SubscriptionCount == 0 && Probe.InterestedStreamCount == 0 && Probe.ActiveDeliveryLoops == 0,
            $"every subscription to be released ({Probe})");
        Assert.Equal(1, Probe.ConnectionCount);
        Assert.Equal(0, client.ActiveSubscriptionCount);

        await client.DisposeAsync();
        await Eventually.TrueAsync(() => Probe.IsEmpty, $"the gateway to be empty ({Probe})");
    }

    [Fact]
    public async Task Disposing_the_client_closes_handles_and_leaves_nothing_on_the_gateway()
    {
        var client = gateway.CreateSdkClient();
        await client.ConnectAsync(Ct);
        var subscription = await client.SubscribeSignalsAsync([LevelA, ReadingA2], new SignalSubscriptionOptions { Delivery = DeliveryMode.EveryObservation }, Ct);
        await using var batches = subscription.ReadAllAsync(Ct).GetAsyncEnumerator(Ct);
        Assert.True(await batches.MoveNextAsync().AsTask().WaitAsync(KestrelGateway.HangGuard, Ct));

        await client.DisposeAsync();
        await client.DisposeAsync();

        Assert.Equal(SubscriptionStatus.Closed, subscription.Status);
        await subscription.Completion.WaitAsync(KestrelGateway.HangGuard, Ct);
        await subscription.DisposeAsync();

        // Buffered batches drain, then enumeration ends.
        while (await batches.MoveNextAsync().AsTask().WaitAsync(KestrelGateway.HangGuard, Ct))
        {
        }

        await Eventually.TrueAsync(() => Probe.IsEmpty, $"the gateway to be empty ({Probe})");
        await Assert.ThrowsAsync<ObjectDisposedException>(() => client.UnsubscribeAsync(subscription, Ct));
    }

    [Fact]
    public async Task Disconnect_closes_subscriptions_and_the_client_can_connect_again()
    {
        await using var client = gateway.CreateSdkClient();
        await client.ConnectAsync(Ct);
        var first = await client.SubscribeSignalsAsync([LevelA], null, Ct);
        var firstGeneration = first.Ack.Generation;

        await client.DisconnectAsync(Ct);

        Assert.Equal(ConnectionStatus.Disconnected, client.Status);
        Assert.Equal(SubscriptionStatus.Closed, first.Status);
        await Eventually.TrueAsync(() => Probe.IsEmpty, $"the gateway to be empty ({Probe})");
        await Assert.ThrowsAsync<InvalidOperationException>(() => client.SubscribeSignalsAsync([LevelA], null, Ct));

        // REST is independent of the real-time connection.
        Assert.Equal(4, (await client.GetCatalogAsync(cancellationToken: Ct)).Signals.Count);

        await client.ConnectAsync(Ct);
        await using var second = await client.SubscribeSignalsAsync([LevelA], new SignalSubscriptionOptions { SubscriptionId = first.SubscriptionId }, Ct);
        Assert.True(second.Ack.Generation > firstGeneration);
        Assert.Equal(1, Probe.ConnectionCount);
        Assert.Equal(1, Probe.SubscriptionCount);
    }

    [Fact]
    public async Task A_full_buffer_under_the_fault_policy_faults_the_handle_and_releases_it_on_the_gateway()
    {
        await using var client = new CommunicationClient(gateway.Options(), logger: new HubFaultTests.BrokenSink());
        await client.ConnectAsync(Ct);

        var subscription = await client.SubscribeSignalsAsync(
            [LevelA],
            new SignalSubscriptionOptions { Delivery = DeliveryMode.EveryObservation, IncludeSnapshot = false, BufferCapacity = 1, OverflowPolicy = SubscriptionOverflowPolicy.Fault },
            Ct);

        // Never read: the second batch overflows the one-batch buffer.
        var failure = await Assert.ThrowsAsync<MoavSubscriptionException>(() => subscription.Completion.WaitAsync(KestrelGateway.HangGuard, Ct));

        Assert.Equal(MoavSubscriptionException.BufferOverflowCode, failure.Code);
        Assert.Equal(SubscriptionStatus.Faulted, subscription.Status);
        Assert.Same(failure, subscription.Failure);
        var read = new List<SignalBatch>();
        var thrown = await Assert.ThrowsAsync<MoavSubscriptionException>(async () =>
        {
            await foreach (var batch in subscription.ReadAllAsync(Ct))
            {
                read.Add(batch);
            }
        });
        Assert.Same(failure, thrown);
        Assert.Equal(1, Assert.Single(read).BatchSequence);
        await Eventually.TrueAsync(() => Probe.SubscriptionCount == 0 && Probe.ActiveDeliveryLoops == 0, $"the faulted subscription to be released ({Probe})");
        Assert.Equal(ConnectionStatus.Connected, client.Status);
    }

    [Fact]
    public async Task A_full_buffer_under_drop_oldest_keeps_the_newest_batches_and_counts_the_loss()
    {
        await using var client = gateway.CreateSdkClient(options => options.SubscriptionBufferCapacity = 2);
        await client.ConnectAsync(Ct);

        await using var subscription = await client.SubscribeSignalsAsync(
            [LevelA],
            new SignalSubscriptionOptions { Delivery = DeliveryMode.EveryObservation, IncludeSnapshot = false },
            Ct);
        Assert.Equal(2, subscription.BufferCapacity);
        Assert.Equal(SubscriptionOverflowPolicy.DropOldest, subscription.OverflowPolicy);

        await Eventually.TrueAsync(() => subscription.DroppedBatches > 0, "a dropped batch");

        Assert.Equal(SubscriptionStatus.Live, subscription.Status);
        await using var batches = subscription.ReadAllAsync(Ct).GetAsyncEnumerator(Ct);
        Assert.True(await batches.MoveNextAsync().AsTask().WaitAsync(KestrelGateway.HangGuard, Ct));
        Assert.True(batches.Current.BatchSequence > 1, "The oldest batch should have been dropped.");
    }

    [Fact]
    public async Task Losing_the_gateway_interrupts_subscriptions_and_disposal_stops_reconnecting()
    {
        var client = gateway.CreateSdkClient(options =>
        {
            options.ConnectTimeout = TimeSpan.FromSeconds(5);
            options.RequestTimeout = TimeSpan.FromSeconds(2);
        });
        ISignalSubscription subscription;
        try
        {
            await client.ConnectAsync(Ct);
            subscription = await client.SubscribeSignalsAsync([LevelA], new SignalSubscriptionOptions { Delivery = DeliveryMode.EveryObservation }, Ct);

            await gateway.DisposeAsync().AsTask().WaitAsync(KestrelGateway.HangGuard, Ct);

            // A dropped transport interrupts (not terminal: decided by the reconnect, which cannot succeed here, or by disposal);
            // a graceful server close ends the subscription at once.
            await Eventually.TrueAsync(
                () => subscription.Status is SubscriptionStatus.Interrupted or SubscriptionStatus.Faulted,
                $"the subscription to be interrupted or faulted (now {subscription.Status})");
            Assert.IsType<MoavConnectionException>(subscription.Failure);
            Assert.Equal(subscription.Status == SubscriptionStatus.Faulted, subscription.Completion.IsCompleted);
            Assert.True(client.Status is ConnectionStatus.Reconnecting or ConnectionStatus.Disconnected, $"Status {client.Status}.");
            // While reconnecting, a subscribe waits (within its request deadline) for a verified connection that never comes.
            await Assert.ThrowsAsync<MoavConnectionException>(() => client.SubscribeSignalsAsync([LevelA], null, Ct).WaitAsync(KestrelGateway.HangGuard, Ct));
        }
        finally
        {
            await client.DisposeAsync().AsTask().WaitAsync(KestrelGateway.HangGuard, Ct);
        }

        Assert.Equal(ConnectionStatus.Disposed, client.Status);
        Assert.True(subscription.Status is SubscriptionStatus.Closed or SubscriptionStatus.Faulted, $"Status {subscription.Status}.");
        await Task.WhenAny(subscription.Completion).WaitAsync(KestrelGateway.HangGuard, Ct);
    }

    [Fact]
    public async Task Disconnect_during_connect_always_wins_and_the_gateway_stays_disconnected()
    {
        await using var client = gateway.CreateSdkClient();
        for (var round = 0; round < 20; round++)
        {
            var connect = client.ConnectAsync(Ct);
            if (round % 2 == 1)
            {
                await Task.Delay(TimeSpan.FromMilliseconds(round), Ct);
            }

            await client.DisconnectAsync(Ct).WaitAsync(KestrelGateway.HangGuard, Ct);
            try
            {
                await connect.WaitAsync(KestrelGateway.HangGuard, Ct);
            }
            catch (MoavConnectionException)
            {
                // Cancelled by DisconnectAsync.
            }

            Assert.Equal(ConnectionStatus.Disconnected, client.Status);
        }

        await Eventually.TrueAsync(() => Probe.ConnectionCount == 0 && gateway.OpenHubConnections == 0, $"no hub connection ({Probe})");
        await Task.Delay(TimeSpan.FromMilliseconds(300), Ct);
        Assert.Equal(0, Probe.ConnectionCount);
        Assert.Equal(ConnectionStatus.Disconnected, client.Status);
        await Assert.ThrowsAsync<InvalidOperationException>(() => client.SubscribeSignalsAsync([LevelA], null, Ct));
    }

    [Fact]
    public async Task Cancelling_an_unsubscribe_still_releases_the_subscription_on_the_open_connection()
    {
        await using var client = gateway.CreateSdkClient();
        await client.ConnectAsync(Ct);
        var subscription = await client.SubscribeSignalsAsync([LevelA], new SignalSubscriptionOptions { Delivery = DeliveryMode.EveryObservation }, Ct);
        Assert.Equal(1, Probe.SubscriptionCount);
        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(Ct);

        var unsubscribe = client.UnsubscribeAsync(subscription, cancel.Token);
        await cancel.CancelAsync();
        try
        {
            await unsubscribe.WaitAsync(KestrelGateway.HangGuard, Ct);
        }
        catch (OperationCanceledException)
        {
            // The wait was cancelled; the release continues.
        }

        Assert.Equal(SubscriptionStatus.Closed, subscription.Status);
        await Eventually.TrueAsync(
            () => Probe.SubscriptionCount == 0 && Probe.InterestedStreamCount == 0 && Probe.ActiveDeliveryLoops == 0 && client.ActiveSubscriptionCount == 0,
            $"the release to complete ({Probe}, client={client.ActiveSubscriptionCount})");
        Assert.Equal(1, Probe.ConnectionCount);
        Assert.Equal(ConnectionStatus.Connected, client.Status);
    }

    [Fact]
    public async Task A_cancelled_subscribe_never_releases_a_later_subscription_with_the_same_id()
    {
        await using var client = gateway.CreateSdkClient();
        await client.ConnectAsync(Ct);
        var options = new SignalSubscriptionOptions { SubscriptionId = "reused", Delivery = DeliveryMode.EveryObservation };

        for (var round = 0; round < 5; round++)
        {
            using var cancel = CancellationTokenSource.CreateLinkedTokenSource(Ct);
            var first = client.SubscribeSignalsAsync([LevelA], options, cancel.Token);
            await cancel.CancelAsync();
            try
            {
                await (await first.WaitAsync(KestrelGateway.HangGuard, Ct)).DisposeAsync();
            }
            catch (OperationCanceledException)
            {
                // Expected: the gateway may have registered it; the client releases it before the ID can be reused.
            }

            await using var second = await client.SubscribeSignalsAsync([LevelA], options, Ct);
            Assert.Equal(SubscriptionStatus.Live, second.Status);

            // A late release of the first attempt must not remove the second.
            await Task.Delay(TimeSpan.FromMilliseconds(200), Ct);
            Assert.Equal(SubscriptionStatus.Live, second.Status);
            Assert.Equal(1, Probe.SubscriptionCount);
            Assert.Equal(1, client.ActiveSubscriptionCount);
            await using var batches = second.ReadAllAsync(Ct).GetAsyncEnumerator(Ct);
            Assert.True(await batches.MoveNextAsync().AsTask().WaitAsync(KestrelGateway.HangGuard, Ct));
        }

        await Eventually.TrueAsync(() => Probe.SubscriptionCount == 0 && client.ActiveSubscriptionCount == 0, $"everything released ({Probe})");
    }

    [Fact]
    public async Task BothKindsShareOneConnectionAndReplaceAtomically()
    {
        await using var client = gateway.CreateSdkClient();
        await client.ConnectAsync(Ct);
        using var fixture = System.Text.Json.JsonDocument.Parse(await File.ReadAllTextAsync(Path.Combine(AppContext.BaseDirectory, "Fixtures", "v1.json"), Ct));
        T Read<T>(string method) => System.Text.Json.JsonSerializer.Deserialize<T>(fixture.RootElement.GetProperty(method), Moav.Contracts.Serialization.MoavJson.Options)!;
        var report = new Moav.Contracts.History.ReportKey(ProviderA, "unit-a", "a.overview");
        await using var r = await client.SubscribeReportsAsync(Read<SubscribeReportsRequest>("SubscribeReports") with { Streams = [report] }, Ct);
        await using var s = await client.SubscribeSignalsAsync(new SubscribeSignalsRequest("s", [LevelA]), Ct);
        Assert.Single(r.Snapshot!.States);
        Assert.Equal(1, gateway.OpenHubConnections);
        Assert.NotEmpty((await r.ReadAllAsync(Ct).FirstAsync(Ct)).Observations);
        Assert.Equal(0, r.Discontinuities);
        await Assert.ThrowsAsync<MoavSubscriptionException>(() => s.UpdateAsync(Read<UpdateSignalSubscriptionRequest>("UpdateSignalSubscription"), Ct));
        Assert.Equal(1, s.Ack.Revision);
        Assert.Equal(LevelA, Assert.Single(s.Streams));
        var change = Read<UpdateReportSubscriptionRequest>("UpdateReportSubscription");
        await Assert.ThrowsAsync<MoavSubscriptionException>(() => r.UpdateAsync(change, Ct));
        Assert.Equal(1, r.Ack.Revision);
        await r.UpdateAsync(change with { Streams = [report] }, Ct);
        Assert.Equal(2, r.Ack.Revision);
        Assert.Empty(r.Snapshot!.States);
        Assert.Equal(DeliveryMode.OnChange, r.Effective!.Delivery);
        Assert.Equal(2, (await r.ReadAllAsync(Ct).FirstAsync(Ct)).SubscriptionRevision);
        await s.UpdateAsync(Read<UpdateSignalSubscriptionRequest>("UpdateSignalSubscription") with { Streams = [LevelA, new(ProviderA, "unit-a2", "a.level")] }, Ct);
        Assert.Equal("unit-a2", Assert.Single(s.Snapshot!.States).EntityId);
        Assert.Equal(DeliveryMode.Latest, s.Effective!.Delivery);
        Assert.Equal(2, (await s.ReadAllAsync(Ct).FirstAsync(Ct)).SubscriptionRevision);
    }

    [Fact]
    public async Task A_compatible_reconnect_restores_the_handle_with_a_snapshot()
    {
        await using var client = gateway.CreateSdkClient();
        await client.ConnectAsync(Ct);
        var subscription = await client.SubscribeSignalsAsync([LevelA], new SignalSubscriptionOptions { SubscriptionId = "again" }, Ct);

        var generation = subscription.Ack.Generation;
        gateway.AbortHubConnections();
        await Eventually.TrueAsync(() => subscription.Status == SubscriptionStatus.Live && subscription.Snapshot?.Generation > generation, "restored snapshot");
        Assert.False(subscription.Completion.IsCompleted);
        Assert.Null(subscription.Failure);
        await Eventually.TrueAsync(() => Probe.ConnectionCount == 1 && Probe.SubscriptionCount == 1, $"one connection and one subscription ({Probe})");
    }

    [Fact]
    public async Task An_incompatible_gateway_after_reconnect_stops_reconnecting_and_faults_handles()
    {
        using var handler = new InterceptingHandler();
        using var http = new HttpClient(handler);
        await using var client = new CommunicationClient(gateway.Options(), http);
        await client.ConnectAsync(Ct);
        var subscription = await client.SubscribeSignalsAsync([LevelA], null, Ct);

        handler.AdvertiseApiVersion("2.0");
        gateway.AbortHubConnections();

        var failure = await Assert.ThrowsAsync<MoavCompatibilityException>(() => subscription.Completion.WaitAsync(KestrelGateway.HangGuard, Ct));
        Assert.Equal("2.0", failure.ServerApiVersion);
        Assert.Equal(SubscriptionStatus.Faulted, subscription.Status);
        await Eventually.TrueAsync(() => client.Status == ConnectionStatus.Incompatible, $"the incompatible status (now {client.Status})");
        await Eventually.TrueAsync(() => Probe.IsEmpty, $"the gateway to be empty ({Probe})");
        await Task.Delay(TimeSpan.FromMilliseconds(1500), Ct);
        Assert.Equal(0, Probe.ConnectionCount);
        Assert.Equal(0, client.ActiveSubscriptionCount);
        await Assert.ThrowsAsync<MoavCompatibilityException>(() => client.SubscribeSignalsAsync([LevelA], null, Ct));
        await Assert.ThrowsAsync<MoavCompatibilityException>(() => client.ConnectAsync(Ct));

        // Compatible again: an explicit connect recovers.
        handler.AdvertiseApiVersion(null);
        await client.ConnectAsync(Ct);
        Assert.Equal(ConnectionStatus.Connected, client.Status);
    }

    [Fact]
    public async Task A_transient_failure_at_startup_is_retried()
    {
        using var handler = new InterceptingHandler();
        using var http = new HttpClient(handler);
        await using var client = new CommunicationClient(gateway.Options(options => options.MaxRetryAttempts = 1), http);
        handler.FailNextSystemInfo(1);

        await client.ConnectAsync(Ct).WaitAsync(KestrelGateway.HangGuard, Ct);

        Assert.Equal(ConnectionStatus.Connected, client.Status);
        Assert.Equal(2, handler.SystemInfoRequests);
        await using var subscription = await client.SubscribeSignalsAsync([LevelA], null, Ct);
        Assert.Equal(1, Probe.SubscriptionCount);
    }

    private sealed class RetryClock(bool fail) : FakeTimeProvider
    {
        public System.Collections.Concurrent.ConcurrentQueue<TimeSpan> Delays { get; } = new();

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            if (fail && dueTime >= TimeSpan.FromDays(1))
            {
                throw new InvalidOperationException("Synthetic timer failure");
            }

            var timer = base.CreateTimer(callback, state, dueTime, period);
            if (dueTime >= TimeSpan.FromDays(1))
            {
                Delays.Enqueue(dueTime);
            }

            return timer;
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Reconnect_verification_resolves_after_a_long_retry_or_timer_failure(bool fail)
    {
        var clock = new RetryClock(fail);
        using var handler = new InterceptingHandler { RetryAfter = TimeSpan.FromDays(60) };
        using var http = new HttpClient(handler);
        await using var client = new CommunicationClient(gateway.Options(o => o.TimeProvider = clock), http);
        await client.ConnectAsync(Ct);
        await using var handle = await client.SubscribeSignalsAsync([LevelA], null, Ct);
        handler.FailNextSystemInfo(1);
        gateway.AbortHubConnections();
        if (fail)
        {
            var error = await Assert.ThrowsAsync<MoavConnectionException>(() => handle.Completion.WaitAsync(KestrelGateway.HangGuard, Ct));
            Assert.IsType<InvalidOperationException>(error.InnerException);
            Assert.Equal(ConnectionStatus.Disconnected, client.Status);
            return;
        }

        var remaining = TimeSpan.FromDays(60);
        while (remaining > TimeSpan.Zero)
        {
            await Eventually.TrueAsync(() => !clock.Delays.IsEmpty, "retry timer scheduled");
            Assert.True(clock.Delays.TryDequeue(out var delay));
            Assert.InRange(delay, TimeSpan.FromDays(1), TimeSpan.FromMilliseconds(uint.MaxValue - 1));
            Assert.Equal(2, handler.SystemInfoRequests);
            Assert.Equal(ConnectionStatus.Reconnecting, client.Status);
            clock.Advance(delay);
            remaining -= delay;
        }

        Assert.Equal(TimeSpan.Zero, remaining);
        await Eventually.TrueAsync(() => client.Status == ConnectionStatus.Connected, "verified after retry");
        Assert.Equal(3, handler.SystemInfoRequests);
    }

    [Fact]
    public async Task Reconnect_verification_retries_transient_failures_and_keeps_callers_waiting_until_it_finds_incompatibility()
    {
        using var handler = new InterceptingHandler();
        using var http = new HttpClient(handler);
        await using var client = new CommunicationClient(gateway.Options(), http);
        var accepted = gateway.HubConnectionsAccepted;
        await client.ConnectAsync(Ct);
        var before = handler.SystemInfoRequests;

        // Two transient failures (immediate retry, then about one second), then an incompatible answer.
        handler.FailNextSystemInfo(2);
        handler.AdvertiseApiVersion("2.0");
        await Eventually.TrueAsync(() => gateway.HubConnectionsAccepted > accepted, "the gateway to track the connection");
        gateway.AbortHubConnections();

        await Eventually.TrueAsync(() => handler.SystemInfoRequests >= before + 2, "two failed verification attempts");
        var connect = client.ConnectAsync(Ct);
        var subscribe = client.SubscribeSignalsAsync([LevelA], null, Ct);
        if (handler.SystemInfoRequests == before + 2)
        {
            // Unverified: not connected, and neither call completes.
            Assert.Equal(ConnectionStatus.Reconnecting, client.Status);
            await Task.Delay(TimeSpan.FromMilliseconds(200), Ct);
            Assert.False(connect.IsCompleted);
            Assert.False(subscribe.IsCompleted);
        }

        await Assert.ThrowsAsync<MoavCompatibilityException>(() => connect.WaitAsync(KestrelGateway.HangGuard, Ct));
        await Assert.ThrowsAsync<MoavCompatibilityException>(() => subscribe.WaitAsync(KestrelGateway.HangGuard, Ct));
        Assert.Equal(before + 3, handler.SystemInfoRequests);
        Assert.Equal(ConnectionStatus.Incompatible, client.Status);
        await Eventually.TrueAsync(() => Probe.ConnectionCount == 0, $"the connection to be stopped ({Probe})");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_stale_verification_failure_cannot_stop_a_verified_transport(bool missingEndpoint)
    {
        using var handler = new InterceptingHandler();
        using var http = new HttpClient(handler);
        await using var client = new CommunicationClient(gateway.Options(), http);
        await client.ConnectAsync(Ct);
        await Eventually.TrueAsync(() => gateway.OpenHubConnections == 1, "initial connection");
        var paused = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var resume = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var processed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        client.VerificationFailureProcessedForTests = () => processed.TrySetResult();
        client.BeforeVerificationFailureForTests = () =>
        {
            paused.TrySetResult();
            return resume.Task.WaitAsync(KestrelGateway.HangGuard, Ct);
        };
        handler.MissingEndpoint = missingEndpoint;
        handler.AdvertiseApiVersion("99.0");
        gateway.AbortHubConnections();
        await paused.Task.WaitAsync(KestrelGateway.HangGuard, Ct);
        await Eventually.TrueAsync(() => gateway.HubConnectionsAccepted >= 2, "first reconnect");
        handler.MissingEndpoint = false;
        handler.AdvertiseApiVersion(null);
        gateway.AbortHubConnections();
        await Eventually.TrueAsync(() => gateway.HubConnectionsAccepted >= 3 && client.Status == ConnectionStatus.Connected, "second verification");
        resume.SetResult();
        await processed.Task.WaitAsync(KestrelGateway.HangGuard, Ct);
        Assert.Equal(ConnectionStatus.Connected, client.Status);
        await client.ConnectAsync(Ct).WaitAsync(KestrelGateway.HangGuard, Ct);
        Assert.Equal(3, handler.SystemInfoRequests);
        await using var subscription = await client.SubscribeSignalsAsync([LevelA], null, Ct);
        Assert.Equal(SubscriptionStatus.Live, subscription.Status);
    }

    [Fact]
    public async Task A_verification_superseded_by_another_loss_never_authorizes_the_next_connection()
    {
        using var handler = new InterceptingHandler();
        using var http = new HttpClient(handler);
        await using var client = new CommunicationClient(gateway.Options(), http);
        var initial = gateway.HubConnectionsAccepted;
        await client.ConnectAsync(Ct);
        await Eventually.TrueAsync(() => gateway.HubConnectionsAccepted > initial, "the gateway to track the connection");
        var staleRead = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseStale = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var hooked = 0;
        client.VerificationReadHookForTests = () =>
        {
            if (Interlocked.Increment(ref hooked) != 1)
            {
                return Task.CompletedTask;
            }

            staleRead.TrySetResult();
            return releaseStale.Task;
        };

        // First loss: its verification read a compatible answer and is held before applying it.
        var accepted = gateway.HubConnectionsAccepted;
        gateway.AbortHubConnections();
        await staleRead.Task.WaitAsync(KestrelGateway.HangGuard, Ct);

        // The client can see the reconnected transport before the gateway's tracker does: abort it only once tracked.
        await Eventually.TrueAsync(() => gateway.HubConnectionsAccepted > accepted, "the gateway to track the reconnected transport");

        // Second loss while it is held; the new verification fails twice (immediately, then retried after about 1 s).
        var before = handler.SystemInfoRequests;
        handler.FailNextSystemInfo(2);
        gateway.AbortHubConnections();
        await Eventually.TrueAsync(() => handler.SystemInfoRequests >= before + 2, "two failed verification attempts of the second loss");
        var connect = client.ConnectAsync(Ct);

        // The superseded verification resumes with its compatible answer: it must not authorize the new connection.
        releaseStale.SetResult();
        if (handler.SystemInfoRequests == before + 2)
        {
            await Task.Delay(TimeSpan.FromMilliseconds(300), Ct);
            if (handler.SystemInfoRequests == before + 2)
            {
                Assert.Equal(ConnectionStatus.Reconnecting, client.Status);
                Assert.False(connect.IsCompleted);
            }
        }

        // The current verification succeeds on its retry.
        await connect.WaitAsync(KestrelGateway.HangGuard, Ct);
        Assert.Equal(ConnectionStatus.Connected, client.Status);
        Assert.Equal(before + 3, handler.SystemInfoRequests);
        await using var subscription = await client.SubscribeSignalsAsync([LevelA], null, Ct);
        Assert.Equal(1, Probe.SubscriptionCount);
    }

    [Fact]
    public async Task Connect_waits_for_a_fresh_verification_even_when_signalr_raises_the_loss_late()
    {
        // SignalR raises Reconnecting/Reconnected without awaiting them: the loss handler is held while SignalR reconnects,
        // so the client must notice the new transport itself and never report Connected on the previous verification.
        await using var client = gateway.CreateSdkClient();
        var accepted = gateway.HubConnectionsAccepted;
        await client.ConnectAsync(Ct);
        await Eventually.TrueAsync(() => gateway.HubConnectionsAccepted > accepted, "the gateway to track the connection");
        var lossEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseLoss = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var verifyEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseVerify = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        client.ConnectionLostHookForTests = () =>
        {
            lossEntered.TrySetResult();
            return releaseLoss.Task;
        };
        client.VerificationReadHookForTests = () =>
        {
            verifyEntered.TrySetResult();
            return releaseVerify.Task;
        };

        gateway.AbortHubConnections();
        await lossEntered.Task.WaitAsync(KestrelGateway.HangGuard, Ct);
        Assert.Equal(ConnectionStatus.Reconnecting, client.Status);
        var connect = client.ConnectAsync(Ct);
        var subscribe = client.SubscribeSignalsAsync([LevelA], null, Ct);

        // The reconnected transport is being verified (the loss handler is still held): nothing reports Connected yet.
        await verifyEntered.Task.WaitAsync(KestrelGateway.HangGuard, Ct);
        await Task.Delay(TimeSpan.FromMilliseconds(200), Ct);
        Assert.Equal(ConnectionStatus.Reconnecting, client.Status);
        Assert.False(connect.IsCompleted, connect.Exception?.ToString());
        Assert.False(subscribe.IsCompleted, subscribe.Exception?.ToString());

        // Cancelling a waiting connect is honoured.
        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        var cancelled = client.ConnectAsync(cancel.Token);
        await cancel.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => cancelled.WaitAsync(KestrelGateway.HangGuard, Ct));

        client.VerificationReadHookForTests = null;
        releaseVerify.SetResult();
        await connect.WaitAsync(KestrelGateway.HangGuard, Ct);
        Assert.Equal(ConnectionStatus.Connected, client.Status);
        await using var subscription = await subscribe.WaitAsync(KestrelGateway.HangGuard, Ct);
        Assert.Equal(SubscriptionStatus.Live, subscription.Status);

        // The late loss handler finds nothing left to process: the new subscription and the connection are untouched.
        client.ConnectionLostHookForTests = null;
        releaseLoss.SetResult();
        await Task.Delay(TimeSpan.FromMilliseconds(200), Ct);
        Assert.Equal(ConnectionStatus.Connected, client.Status);
        Assert.Equal(SubscriptionStatus.Live, subscription.Status);
        Assert.Equal(1, Probe.SubscriptionCount);
    }

    [Fact]
    public async Task RemovedDisposedAndLiveOnlySelectionsRecoverIndependently()
    {
        using var handler = new ReplayHandler();
        using var http = new HttpClient(handler);
        await using var client = new CommunicationClient(gateway.Options(), http);
        await client.ConnectAsync(Ct);
        var removed = await client.SubscribeSignalsAsync([ReadingA2], null, Ct);
        var kept = await client.SubscribeSignalsAsync([LevelA], new SignalSubscriptionOptions { Recovery = new(RecoveryMode.LiveOnly) }, Ct);
        var disposed = await client.SubscribeSignalsAsync([LevelA], null, Ct);
        handler.RemoveReading = true;
        gateway.AbortHubConnections();
        await disposed.DisposeAsync();
        var failure = await Assert.ThrowsAsync<MoavSubscriptionException>(() => removed.Completion.WaitAsync(KestrelGateway.HangGuard, Ct));
        Assert.Equal("STREAM_REMOVED", failure.Code);
        await Eventually.TrueAsync(() => kept.Status == SubscriptionStatus.Live && kept.Snapshot == null, "live-only reconnect");
        Assert.Equal(SubscriptionStatus.Closed, disposed.Status);
        Assert.Equal(1, Probe.SubscriptionCount);
    }

    [Theory]
    [InlineData("complete")]
    [InlineData("partial")]
    [InlineData("unknown")]
    [InlineData("confirmed")]
    [InlineData("foreign")]
    [InlineData("expired")]
    [InlineData("overflow")]
    [InlineData("old")]
    [InlineData("full")]
    [InlineData("pending")]
    [InlineData("lagging")]
    public async Task ReconnectScansCommittedOccurrencesAndDisclosesLoss(string scenario)
    {
        using var handler = new ReplayHandler { Scenario = scenario };
        using var http = new HttpClient(handler);
        // Persistently unknown coverage ends at the recovery deadline, which is the request timeout.
        await using var client = new CommunicationClient(gateway.Options(o =>
        {
            if (scenario == "unknown") { o.RequestTimeout = TimeSpan.FromSeconds(3); }
        }), http);
        await client.ConnectAsync(Ct);
        var handle = await client.SubscribeSignalsAsync([LevelA, new(ProviderA, "unit-a", "a.phase")], new SignalSubscriptionOptions
        {
            Delivery = DeliveryMode.EveryObservation,
            BufferCapacity = scenario == "full" ? 1 : 100,
            OverflowPolicy = SubscriptionOverflowPolicy.DropOldest,
            Recovery = new(RecoveryMode.HistoricalBackfill, TimeSpan.FromSeconds(30), scenario == "overflow" ? 1 : 100)
        }, Ct);
        var generation = handle.Ack.Generation;
        if (scenario == "full")
        {
            // A live batch delivered before the outage may occupy the only slot, and recovery never overwrites it.
            // Read it while the scan is held: nothing but recovery publishes to the buffer then.
            handler.BeforeFirstScan = async token =>
            {
                await using var queued = handle.ReadAllAsync(token).GetAsyncEnumerator(token);
                while (((Internal.SignalSubscription)handle).QueuedBatches > 0)
                {
                    Assert.True(await queued.MoveNextAsync());
                }
            };
        }
        gateway.AbortHubConnections();
        await Eventually.TrueAsync(() => handle.LastRecovery != null, "recovery result");
        Assert.True(handle.Snapshot!.Generation > generation);
        Assert.Equal(scenario is "complete" or "confirmed" or "old" or "pending" or "lagging", handle.LastRecovery!.Complete);
        // A commit older than the window was delivered before the outage: it is skipped, not replayed or reported.
        if (scenario == "old") { Assert.Equal("end", handle.LastRecovery.Checkpoint!.Token); }
        if (scenario == "unknown") { Assert.Equal("Recovery timed out", handle.LastRecovery.Reason); }
        if (scenario is "complete" or "confirmed" or "pending" or "lagging")
        {
            Assert.Equal("end", handle.LastRecovery.Checkpoint!.Token);
            Assert.Equal(3, handler.Scans);
            await using var batches = handle.ReadAllAsync(Ct).GetAsyncEnumerator(Ct);
            await ReadThroughRecoveredAsync(batches, generation);
        }
        if (scenario == "full") { Assert.Equal("page", handle.LastRecovery.Checkpoint!.Token); Assert.Equal(2, handler.Scans); }
        if (scenario is "expired" or "foreign")
        {
            Assert.True(handle.LastRecovery.SnapshotRequired);
        }
    }

    [Fact]
    public async Task RecoveredHistorySitsBetweenBatchesQueuedBeforeTheOutageAndLaterLiveBatches()
    {
        using var handler = new ReplayHandler();
        using var http = new HttpClient(handler);
        await using var client = new CommunicationClient(gateway.Options(), http);
        await client.ConnectAsync(Ct);
        await using var handle = await client.SubscribeSignalsAsync([LevelA, new(ProviderA, "unit-a", "a.phase")], new SignalSubscriptionOptions
        {
            Delivery = DeliveryMode.EveryObservation,
            Recovery = new(RecoveryMode.HistoricalBackfill, TimeSpan.FromSeconds(30))
        }, Ct);
        var subscription = (Internal.SignalSubscription)handle;
        var generation = handle.Ack.Generation;

        // Both sides of the race are forced: an unread batch at the outage, and a live batch arriving before the history.
        await Eventually.TrueAsync(() => subscription.QueuedBatches > 0, "a live batch queued before the outage");
        handler.BeforeFirstScan = _ => Eventually.TrueAsync(() => subscription.HeldBatches > 0, "a live batch arriving during recovery");
        gateway.AbortHubConnections();
        await Eventually.TrueAsync(() => handle.LastRecovery != null, "recovery result");
        Assert.True(handle.LastRecovery!.Complete, handle.LastRecovery.Reason);

        await using var batches = handle.ReadAllAsync(Ct).GetAsyncEnumerator(Ct);
        var queued = await ReadThroughRecoveredAsync(batches, generation);
        Assert.NotEmpty(queued);
        Assert.Equal(1, queued[0].BatchSequence);
    }

    /// <summary>
    /// Reads across a reconnect with backfill. Unread batches of the old generation stay queued and come first, then the
    /// recovered history (batch sequence 0), then the new generation's live batches. Returns the old generation's batches.
    /// </summary>
    private static async Task<List<SignalBatch>> ReadThroughRecoveredAsync(IAsyncEnumerator<SignalBatch> batches, long generation)
    {
        async Task<SignalBatch> NextAsync()
        {
            Assert.True(await batches.MoveNextAsync().AsTask().WaitAsync(KestrelGateway.HangGuard, Ct));
            return batches.Current;
        }

        var queued = new List<SignalBatch>();
        var recovered = await NextAsync();
        while (recovered.Generation == generation)
        {
            Assert.True(recovered.BatchSequence > 0);
            queued.Add(recovered);
            recovered = await NextAsync();
        }

        Assert.Equal(0, recovered.BatchSequence);
        Assert.Equal(2, recovered.Observations.Count);
        Assert.All(recovered.Observations, x => Assert.Equal("older-runtime", x.GatewaySessionId));
        var live = await NextAsync();
        Assert.Equal(recovered.Generation, live.Generation);
        Assert.True(live.BatchSequence > 0);
        return queued;
    }

    [Fact]
    public async Task DisposingDuringRecoveryCancelsHistoryAndReleasesRegistration()
    {
        using var handler = new ReplayHandler { Scenario = "blocked" };
        using var http = new HttpClient(handler);
        await using var client = new CommunicationClient(gateway.Options(), http);
        await client.ConnectAsync(Ct);
        var handle = await client.SubscribeReportsAsync(new("reports", [new(ProviderA, "unit-a", "a.overview")]), new RecoveryOptions(RecoveryMode.HistoricalBackfill, TimeSpan.FromMinutes(1)), Ct);
        gateway.AbortHubConnections();
        await Eventually.TrueAsync(() => handler.Scans > 0, "pending backfill");
        await handle.DisposeAsync().AsTask().WaitAsync(KestrelGateway.HangGuard, Ct);
        Assert.Equal(SubscriptionStatus.Closed, handle.Status);
        Assert.True(handler.Cancelled);
        await Eventually.TrueAsync(() => Probe.SubscriptionCount == 0, "released registration");
    }

    [Fact]
    public async Task LiveOverlapIsPublishedOnceAndGlobalSequenceHolesAreNormal()
    {
        using var handler = new ReplayHandler { Scenario = "overlap" };
        using var http = new HttpClient(handler);
        await using var client = new CommunicationClient(gateway.Options(), http);
        await client.ConnectAsync(Ct);
        var options = new SignalSubscriptionOptions { Delivery = DeliveryMode.EveryObservation };
        await using var peer = await client.SubscribeSignalsAsync([LevelA], options, Ct);
        await using var recovering = await client.SubscribeSignalsAsync([LevelA], new SignalSubscriptionOptions
        {
            Delivery = DeliveryMode.EveryObservation,
            Recovery = new(RecoveryMode.HistoricalBackfill, TimeSpan.FromMinutes(1))
        }, Ct);
        handler.Overlap = async token =>
        {
            var boundary = recovering.Snapshot!.BoundarySequence;
            var live = await peer.ReadAllAsync(token).FirstAsync(b => b.Observations[0].IngestionSequence > boundary, token);
            return live.Observations[0];
        };
        var generation = recovering.Ack.Generation;
        gateway.AbortHubConnections();
        await Eventually.TrueAsync(() => recovering.LastRecovery != null, "completed overlapping scan");
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        timeout.CancelAfter(KestrelGateway.HangGuard);
        // Batches still unread from before the outage come first; the recovered occurrence leads the new generation.
        var batches = new List<SignalBatch>();
        var resumed = 0;
        await foreach (var batch in recovering.ReadAllAsync(timeout.Token))
        {
            batches.Add(batch);
            if (batch.Generation == generation)
            {
                continue;
            }

            if (resumed == 0)
            {
                Assert.Equal(0, batch.BatchSequence);
            }

            if (++resumed == 5)
            {
                break;
            }
        }
        var observations = batches.SelectMany(b => b.Observations).ToArray();
        Assert.Equal(observations.Length, observations.Select(o => o.ObservationRef).Distinct().Count());
        Assert.True(observations.Max(o => o.IngestionSequence) - observations.Min(o => o.IngestionSequence) >= observations.Length);
        Assert.Equal(0, recovering.Discontinuities);
    }

    private sealed class ReplayHandler() : DelegatingHandler(new SocketsHttpHandler())
    {
        public bool RemoveReading;
        public string Scenario = "complete";
        public int Scans;
        public bool Cancelled;
        public Func<CancellationToken, Task<Moav.Contracts.Observations.SignalObservation>>? Overlap;
        public Func<CancellationToken, Task>? BeforeFirstScan;
        private int checks;
        private static HttpResponseMessage Json<T>(T data) => FakeHandler.Json(HttpStatusCode.OK, JsonSerializer.Serialize(data, MoavJson.Options));

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var path = request.RequestUri!.AbsolutePath;
            if (path.EndsWith("/availability", StringComparison.Ordinal))
            {
                var n = ++checks;
                var now = DateTimeOffset.UtcNow;
                ReceiptRange range = new(now.AddMinutes(-1), now);
                // Call 1 captures the baseline at subscription; recovery starts with call 2.
                var status = Scenario switch
                {
                    "partial" => Continuity.Partial,
                    "confirmed" when n == 3 => Continuity.Unknown,
                    "pending" when n is > 1 and < 6 => Continuity.Unknown,
                    "unknown" when n > 1 => Continuity.Unknown,
                    _ => Continuity.Complete
                };
                var token = n == 1 ? "start" : n == 2 || Scenario == "pending" && n <= 6 ? "middle" : "end";
                var lag = Scenario == "lagging" ? 5 : n == 2 ? 5 : 0;
                return Json(new HistoryAvailability(new(Scenario == "foreign" && n > 1 ? "changed" : "store", token), lag, Scenario == "lagging", range, new(range, status, [], [range])));
            }
            if (path.EndsWith("/recovery/query", StringComparison.Ordinal))
            {
                if (++Scans == 1 && BeforeFirstScan != null) { await BeforeFirstScan(cancellationToken); }
                if (Scenario == "blocked")
                {
                    try { await Task.Delay(Timeout.Infinite, cancellationToken); }
                    finally { Cancelled = cancellationToken.IsCancellationRequested; }
                }
                if (Scenario == "expired") { return FakeHandler.Problem(HttpStatusCode.Gone, HistoryErrors.ExpiredCheckpoint); }
                if (Scenario == "overflow") { await Task.Delay(400, cancellationToken); }
                var query = JsonSerializer.Deserialize<RecoveryQuery>(await request.Content!.ReadAsStringAsync(cancellationToken), MoavJson.Options)!;
                var now = Scenario == "old" ? DateTimeOffset.UtcNow.AddMinutes(-2) : DateTimeOffset.UtcNow;
                var through = query.Through!;
                var position = Scans == 1 ? new HistoryPosition("store", "page") : through;
                if (Scans == 2)
                {
                    Assert.Equal("page", query.After.Token);
                    Assert.Equal("middle", through.Token);
                }
                var data = JsonSerializer.SerializeToElement(new { level = 2, phase = "idle" });
                Moav.Contracts.Observations.ReportObservation report = new(ProviderA, "unit-a", "a.overview", "r", 1, null, null, "older-runtime", 1, "same-parent", null, now, data, Moav.Contracts.Quality.Validity.Valid, 0);
                string[] ids = ["a.level", "a.phase"];
                var signals = ids.Select(id => new Moav.Contracts.Observations.SignalObservation(
                    ProviderA, "unit-a", id, "a.overview", "same-parent", "r", "older-runtime", 1, null, now, now, JsonSerializer.SerializeToElement(2), Moav.Contracts.Quality.Availability.Present, Moav.Contracts.Quality.Validity.Valid, 0)).ToArray();
                if (Scenario == "full")
                {
                    report = report with { ObservationRef = position.Token };
                    signals = signals.Select(o => o with { ObservationRef = position.Token }).ToArray();
                }
                if (Overlap != null)
                {
                    var sample = await Overlap(cancellationToken);
                    report = report with { ObservationRef = sample.ObservationRef, ReceivedTimestamp = sample.ReceivedTimestamp, GatewaySessionId = sample.GatewaySessionId, IngestionSequence = sample.IngestionSequence };
                    signals = [sample];
                }
                return Json(new RecoveryResult(through, [new(position, report, signals)], Scans == 1));
            }
            var response = await base.SendAsync(request, cancellationToken);
            if (RemoveReading && path.EndsWith("/catalog", StringComparison.Ordinal))
            {
                var body = await response.Content.ReadAsStringAsync(cancellationToken);
                response.Content = new StringContent(body.Replace("a.reading-x", "a.removed", StringComparison.Ordinal), System.Text.Encoding.UTF8, "application/json");
            }
            return response;
        }
    }
}
