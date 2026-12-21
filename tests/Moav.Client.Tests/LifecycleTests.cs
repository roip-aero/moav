using Moav.Contracts.Identity;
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
        await using var client = gateway.CreateSdkClient();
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
    public async Task A_closing_delivery_gap_faults_the_handle_with_a_distinct_code()
    {
        await using var client = gateway.CreateSdkClient();
        await client.ConnectAsync(Ct);
        var subscription = await client.SubscribeSignalsAsync([LevelA], new SignalSubscriptionOptions { IncludeSnapshot = false }, Ct);
        var routed = (Internal.SignalSubscription)subscription;

        // The gateway does not emit DeliveryGap yet (pending fix round); dispatch the event exactly as the hub handler does.
        var gap = new DeliveryGap(subscription.Ack.GatewaySessionId, subscription.Ack.Generation, subscription.SubscriptionId, subscription.Ack.Revision, 3, 42, "queueOverflow", Closed: true);
        client.OnDeliveryGap(routed.Connection, gap);

        Assert.Equal(SubscriptionStatus.Faulted, subscription.Status);
        Assert.Equal(42, subscription.LostObservations);
        Assert.Same(gap, subscription.LastDeliveryGap);
        var failure = await Assert.ThrowsAsync<MoavSubscriptionException>(() => subscription.Completion);
        Assert.Equal(MoavSubscriptionException.DeliveryGapCode, failure.Code);
        Assert.Same(gap, failure.Gap);
        await Assert.ThrowsAsync<MoavSubscriptionException>(async () =>
        {
            await foreach (var _ in subscription.ReadAllAsync(Ct))
            {
            }
        });
        Assert.Equal(0, client.ActiveSubscriptionCount);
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

            // Shutting down with an open hub connection takes about 15 s.
            await gateway.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(40), Ct);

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
    public async Task A_compatible_reconnect_faults_interrupted_handles_and_the_id_can_be_used_again()
    {
        await using var client = gateway.CreateSdkClient();
        await client.ConnectAsync(Ct);
        var subscription = await client.SubscribeSignalsAsync([LevelA], new SignalSubscriptionOptions { SubscriptionId = "again" }, Ct);

        gateway.AbortHubConnections();

        var failure = await Assert.ThrowsAsync<MoavConnectionException>(() => subscription.Completion.WaitAsync(KestrelGateway.HangGuard, Ct));
        Assert.True(failure.Message.Contains("Subscribe again", StringComparison.Ordinal), failure.ToString());
        Assert.Equal(SubscriptionStatus.Faulted, subscription.Status);
        await Eventually.TrueAsync(() => client.Status == ConnectionStatus.Connected, "the reconnect");
        Assert.NotNull(client.ConnectedSystemInfo);

        await using var renewed = await client.SubscribeSignalsAsync([LevelA], new SignalSubscriptionOptions { SubscriptionId = "again" }, Ct);
        Assert.Equal(SubscriptionStatus.Live, renewed.Status);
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

    [Fact]
    public async Task A_failed_unsubscribe_is_retried_until_the_gateway_releases_the_subscription()
    {
        await using var client = gateway.CreateSdkClient();
        await client.ConnectAsync(Ct);
        var subscription = await client.SubscribeSignalsAsync([LevelA], new SignalSubscriptionOptions { SubscriptionId = "sticky" }, Ct);
        gateway.Seams.FailNextUnsubscribe(1);

        var unsubscribe = client.UnsubscribeAsync(subscription, Ct);

        // The first invocation failed: the release is not proven, so the ID stays reserved and the gateway still holds it.
        await Eventually.TrueAsync(() => gateway.Seams.UnsubscribeInvocations >= 1, "the first unsubscribe");
        if (gateway.Seams.UnsubscribeInvocations == 1)
        {
            Assert.False(unsubscribe.IsCompleted);
            Assert.Equal(1, client.ActiveSubscriptionCount);
        }

        await unsubscribe.WaitAsync(KestrelGateway.HangGuard, Ct);

        Assert.Equal(2, gateway.Seams.UnsubscribeInvocations);
        Assert.Equal(SubscriptionStatus.Closed, subscription.Status);
        await Eventually.TrueAsync(
            () => Probe.SubscriptionCount == 0 && Probe.InterestedStreamCount == 0 && Probe.ActiveDeliveryLoops == 0,
            $"the gateway registry to be empty ({Probe})");
        Assert.Equal(0, client.ActiveSubscriptionCount);
        Assert.Equal(1, Probe.ConnectionCount);
        Assert.Equal(ConnectionStatus.Connected, client.Status);
    }

    [Fact]
    public async Task A_result_that_contradicts_the_acknowledgement_event_is_a_protocol_error_and_is_released()
    {
        await using var client = gateway.CreateSdkClient();
        await client.ConnectAsync(Ct);
        gateway.Seams.RewriteSubscribeResult = ack => ack with { Revision = ack.Revision + 1 };

        var error = await Assert.ThrowsAsync<MoavSubscriptionException>(() => client.SubscribeSignalsAsync([LevelA], new SignalSubscriptionOptions { SubscriptionId = "odd" }, Ct));

        Assert.Equal(MoavSubscriptionException.ProtocolErrorCode, error.Code);
        Assert.Contains("revision", error.Message, StringComparison.Ordinal);
        await Eventually.TrueAsync(
            () => Probe.SubscriptionCount == 0 && Probe.ActiveDeliveryLoops == 0 && client.ActiveSubscriptionCount == 0,
            $"the subscription to be released ({Probe})");
        Assert.Equal(1, Probe.ConnectionCount);

        gateway.Seams.RewriteSubscribeResult = null;
        await using var renewed = await client.SubscribeSignalsAsync([LevelA], new SignalSubscriptionOptions { SubscriptionId = "odd" }, Ct);
        Assert.Equal(SubscriptionStatus.Live, renewed.Status);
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

    [Fact]
    public async Task A_reservation_that_waits_through_a_reconnect_subscribes_on_the_current_connection()
    {
        await using var client = gateway.CreateSdkClient();
        await client.ConnectAsync(Ct);
        var options = new SignalSubscriptionOptions { SubscriptionId = "same" };
        var first = await client.SubscribeSignalsAsync([LevelA], options, Ct);

        // Its release keeps failing, so the ID stays reserved and the next subscribe with that ID waits.
        gateway.Seams.FailNextUnsubscribe(1000);
        var disposing = first.DisposeAsync().AsTask();
        await Eventually.TrueAsync(() => gateway.Seams.UnsubscribeInvocations >= 1, "the first, failing, unsubscribe");
        var second = client.SubscribeSignalsAsync([LevelA], options, Ct);
        await Task.Delay(TimeSpan.FromMilliseconds(200), Ct);
        Assert.False(second.IsCompleted);

        // The reconnect ends the first registration with the old connection, which frees the ID.
        gateway.AbortHubConnections();
        await using var renewed = await second.WaitAsync(KestrelGateway.HangGuard, Ct);
        gateway.Seams.FailNextUnsubscribe(0);
        await disposing.WaitAsync(KestrelGateway.HangGuard, Ct);
        Assert.Equal(SubscriptionStatus.Live, renewed.Status);
        await Eventually.TrueAsync(() => Probe.SubscriptionCount == 1, $"one registration ({Probe})");

        // Bound to the current connection epoch, so disposal really unsubscribes.
        await renewed.DisposeAsync();
        await Eventually.TrueAsync(() => Probe.SubscriptionCount == 0 && Probe.ActiveDeliveryLoops == 0, $"no registration ({Probe})");
        Assert.Equal(1, Probe.ConnectionCount);
        Assert.Equal(0, client.ActiveSubscriptionCount);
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
    public async Task A_result_with_different_effective_delivery_is_a_protocol_error_and_is_released()
    {
        await using var client = gateway.CreateSdkClient();
        await client.ConnectAsync(Ct);
        gateway.Seams.RewriteSubscribeResult = ack => ack with { Effective = ack.Effective! with { Delivery = DeliveryMode.EveryObservation, IntervalMs = 999 } };

        var error = await Assert.ThrowsAsync<MoavSubscriptionException>(() => client.SubscribeSignalsAsync([LevelA], new SignalSubscriptionOptions { Delivery = DeliveryMode.Latest }, Ct));

        Assert.Equal(MoavSubscriptionException.ProtocolErrorCode, error.Code);
        Assert.Contains("effective", error.Message, StringComparison.Ordinal);
        await Eventually.TrueAsync(
            () => Probe.SubscriptionCount == 0 && Probe.ActiveDeliveryLoops == 0 && client.ActiveSubscriptionCount == 0,
            $"the subscription to be released ({Probe})");
        Assert.Equal(1, Probe.ConnectionCount);
    }
}
