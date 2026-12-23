using System.Diagnostics;
using Microsoft.AspNetCore.SignalR;
using Microsoft.Extensions.Logging;
using Moav.Contracts.Identity;
using Moav.Contracts.Subscriptions;

namespace Moav.Client.Tests;

public sealed class HubFaultTests : IAsyncLifetime
{
    private const string ProviderA = "demo.uav-a";
    private static readonly StreamKey LevelA = new(ProviderA, "unit-a", "a.level");

    private readonly HubSeams faults = new();
    private readonly KestrelGateway gateway;

    public HubFaultTests() => gateway = new KestrelGateway(faults);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private GatewayProbe Probe => gateway.Probe;

    public ValueTask InitializeAsync() => gateway.InitializeAsync();

    public async ValueTask DisposeAsync() => await gateway.DisposeAsync();

    [Fact]
    public async Task Undefined_overflow_override_is_rejected_before_reservation()
    {
        await using var client = gateway.CreateSdkClient();
        await client.ConnectAsync(Ct);
        var invalid = new SignalSubscriptionOptions { OverflowPolicy = (SubscriptionOverflowPolicy)999 };

        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => client.SubscribeSignalsAsync([LevelA], invalid, Ct));

        Assert.Equal(0, client.ActiveSubscriptionCount);
        Assert.Equal(0, Probe.SubscriptionCount);
    }

    [Fact]
    public async Task Reuse_waits_for_old_events_even_after_the_dispatch_timeout()
    {
        var timeout = TimeSpan.FromSeconds(1);
        await using var client = gateway.CreateSdkClient(options => options.RequestTimeout = timeout);
        await client.ConnectAsync(Ct);
        var resume = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        client.BeforeAckDispatchForTests = () => resume.Task.WaitAsync(KestrelGateway.HangGuard, Ct);
        var original = new SignalSubscriptionOptions { SubscriptionId = "delayed", IncludeSnapshot = true };
        try
        {
            var error = await Assert.ThrowsAsync<MoavSubscriptionException>(() => client.SubscribeSignalsAsync([LevelA], original, Ct));
            Assert.Equal(MoavSubscriptionException.ProtocolErrorCode, error.Code);
            await Eventually.TrueAsync(() => faults.UnsubscribeInvocations == 1 && Probe.SubscriptionCount == 0, "gateway release");
            await Task.Delay(timeout + TimeSpan.FromMilliseconds(250), Ct);

            var replacement = client.SubscribeSignalsAsync([LevelA], new SignalSubscriptionOptions
            {
                SubscriptionId = original.SubscriptionId,
                IncludeSnapshot = false,
            }, Ct);
            Assert.Equal(1, client.ActiveSubscriptionCount);
            await Task.Delay(TimeSpan.FromMilliseconds(100), Ct);
            Assert.Equal(0, Probe.SubscriptionCount);
            resume.TrySetResult();

            await using var renewed = await replacement.WaitAsync(KestrelGateway.HangGuard, Ct);
            Assert.Null(renewed.Snapshot);
            Assert.Equal(SubscriptionStatus.Live, renewed.Status);
        }
        finally
        {
            resume.TrySetResult();
        }
    }

    [Fact]
    public async Task Failure_after_registration_releases_the_subscription_without_disconnect()
    {
        await using var client = gateway.CreateSdkClient();
        await client.ConnectAsync(Ct);
        faults.RewriteSubscribeResult = _ => throw new InvalidOperationException("Synthetic failure after registration");

        await Assert.ThrowsAsync<MoavSubscriptionException>(() =>
            client.SubscribeSignalsAsync([LevelA], new SignalSubscriptionOptions(), Ct));

        await Eventually.TrueAsync(() => Probe.SubscriptionCount == 0 && client.ActiveSubscriptionCount == 0, "registration released");
        Assert.Equal(1, faults.UnsubscribeInvocations);
        Assert.Equal(1, Probe.ConnectionCount);
        Assert.Equal(ConnectionStatus.Connected, client.Status);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Subscription_scope_is_forwarded_and_sink_failures_are_isolated(bool failOnBegin)
    {
        using var listener = new ActivityListener
        {
            ShouldListenTo = source => source.Name == "Moav.Client",
            Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllData,
        };
        ActivitySource.AddActivityListener(listener);
        var sink = new ScopeSink(failOnBegin);
        await using var client = new CommunicationClient(gateway.Options(), logger: sink);
        await client.ConnectAsync(Ct);
        string? wireId = null;
        faults.RewriteSubscribeResult = ack =>
        {
            wireId = ack.SubscriptionId;
            return ack;
        };

        await using var handle = await client.SubscribeSignalsAsync([LevelA], new SignalSubscriptionOptions { SubscriptionId = "reader" }, Ct);
        Assert.Equal(SubscriptionStatus.Live, handle.Status);
        Assert.NotNull(wireId);
        Assert.NotEqual(handle.SubscriptionId, wireId);
        Assert.Contains(handle.SubscriptionId, sink.Scope);
        Assert.Contains(wireId, sink.Scope);
        Assert.Equal(!failOnBegin, sink.Disposed);
        Assert.Contains(handle.SubscriptionId, sink.Message);
        Assert.Contains(wireId, sink.Message);
        Assert.Equal(handle.SubscriptionId, sink.Activity?.GetTagItem("moav.subscription.id"));
        Assert.Equal(wireId, sink.Activity?.GetTagItem("moav.subscription.wire_id"));
    }

    private sealed class ScopeSink(bool failOnBegin) : ILogger<CommunicationClient>, IDisposable
    {
        public Activity? Activity { get; private set; }
        public string? Message { get; private set; }
        public string? Scope { get; private set; }
        public bool Disposed { get; private set; }

        public IDisposable BeginScope<TState>(TState state) where TState : notnull
        {
            Scope = state.ToString();
            return failOnBegin ? throw new InvalidOperationException() : this;
        }

        public void Dispose()
        {
            Disposed = true;
            throw new InvalidOperationException();
        }

        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            if (eventId.Name == "LogSubscribed")
            {
                Message = formatter(state, exception);
                Activity = System.Diagnostics.Activity.Current;
            }
        }
    }

    internal sealed class BrokenSink : ILogger<CommunicationClient>
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            if (logLevel == LogLevel.Warning)
            {
                throw new InvalidOperationException("Synthetic sink failure");
            }
        }
    }

    [Fact]
    public async Task A_throwing_status_handler_cannot_prevent_notification_or_cleanup()
    {
        await using var client = new CommunicationClient(gateway.Options(), logger: new BrokenSink());
        await client.ConnectAsync(Ct);
        var handle = await client.SubscribeSignalsAsync([LevelA], new SignalSubscriptionOptions(), Ct);
        var notified = new TaskCompletionSource<SubscriptionStatus>(TaskCreationOptions.RunContinuationsAsynchronously);
        handle.StatusChanged += (_, _) => throw new InvalidOperationException("Synthetic callback failure");
        handle.StatusChanged += (_, _) => notified.TrySetResult(handle.Status);

        await handle.DisposeAsync();

        Assert.Equal(SubscriptionStatus.Closed, await notified.Task.WaitAsync(KestrelGateway.HangGuard, Ct));
        Assert.Equal(0, client.ActiveSubscriptionCount);
        Assert.Equal(0, Probe.SubscriptionCount);
    }

    [Fact]
    public async Task Verification_finishes_old_handles_even_when_loss_processing_is_delayed()
    {
        await using var client = gateway.CreateSdkClient();
        await client.ConnectAsync(Ct);
        var options = new SignalSubscriptionOptions { SubscriptionId = "race" };
        var original = await client.SubscribeSignalsAsync([LevelA], options, Ct);
        using var resume = new ManualResetEventSlim();
        var paused = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        client.BeforeInterruptForTests = () =>
        {
            paused.TrySetResult();
            resume.Wait(KestrelGateway.HangGuard, Ct);
        };

        gateway.AbortHubConnections();
        try
        {
            await paused.Task.WaitAsync(KestrelGateway.HangGuard, Ct);
            await client.ConnectAsync(Ct).WaitAsync(KestrelGateway.HangGuard, Ct);
            Assert.Equal(SubscriptionStatus.Faulted, original.Status);
            await Assert.ThrowsAsync<MoavConnectionException>(() => original.Completion);
            Assert.Equal(0, client.ActiveSubscriptionCount);
            await using var replacement = await client.SubscribeSignalsAsync([LevelA], options, Ct);
            Assert.Equal(SubscriptionStatus.Live, replacement.Status);
        }
        finally
        {
            resume.Set();
        }
    }

    [Theory]
    [InlineData(HubNames.SubscribeSignals)]
    [InlineData(HubNames.Unsubscribe)]
    public async Task A_paused_send_cannot_cross_transports(string method)
    {
        await using var client = gateway.CreateSdkClient();
        await client.ConnectAsync(Ct);
        await Eventually.TrueAsync(() => gateway.OpenHubConnections == 1, "tracked connection");
        var options = new SignalSubscriptionOptions { SubscriptionId = "again" };
        var releasing = method == HubNames.Unsubscribe;
        var handle = releasing ? await client.SubscribeSignalsAsync([LevelA], options, Ct) : null;
        var previousWireId = faults.Accepted?.SubscriptionId;
        var paused = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var resume = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        client.BeforeSendForTests = target =>
        {
            Assert.Equal(method, target);
            paused.SetResult();
            return resume.Task.WaitAsync(KestrelGateway.HangGuard, Ct);
        };
        Task pending = handle is null ? client.SubscribeSignalsAsync([LevelA], options, Ct) : handle.DisposeAsync().AsTask();
        await paused.Task.WaitAsync(KestrelGateway.HangGuard, Ct);
        client.BeforeSendForTests = null;
        var before = gateway.HubConnectionsAccepted;
        gateway.AbortHubConnections();
        await Eventually.TrueAsync(() => gateway.HubConnectionsAccepted > before && client.Status == ConnectionStatus.Connected && Probe.SubscriptionCount == 0, "verified reconnect");
        var replacement = releasing ? await client.SubscribeSignalsAsync([LevelA], options, Ct) : null;
        resume.SetResult();
        if (releasing)
        {
            await pending.WaitAsync(KestrelGateway.HangGuard, Ct);
            Assert.Equal(0, faults.UnsubscribeInvocations);
        }
        else
        {
            await Assert.ThrowsAnyAsync<MoavException>(() => pending);
            await Eventually.TrueAsync(() => client.ActiveSubscriptionCount == 0, "old reservation released");
            Assert.Equal(0, Probe.SubscriptionCount);
            replacement = await client.SubscribeSignalsAsync([LevelA], options, Ct);
        }

        await using var renewed = replacement!;
        Assert.NotEqual(previousWireId, faults.Accepted!.SubscriptionId);
        Assert.Equal(options.SubscriptionId, renewed.Ack.SubscriptionId);
        Assert.Equal(1, Probe.SubscriptionCount);
        var batch = await renewed.ReadAllAsync(Ct).FirstAsync(Ct).AsTask().WaitAsync(KestrelGateway.HangGuard, Ct);
        Assert.Equal(options.SubscriptionId, batch.SubscriptionId);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_malformed_batch_cannot_leave_a_live_handle(bool invalidTimestamp)
    {
        await using var client = gateway.CreateSdkClient();
        await client.ConnectAsync(Ct);
        await using var handle = await client.SubscribeSignalsAsync([LevelA], null, Ct);
        var ack = faults.Accepted!;
        await faults.Caller!.SendAsync(HubNames.SignalBatch, new
        {
            ack.GatewaySessionId,
            ack.Generation,
            ack.SubscriptionId,
            SubscriptionRevision = ack.Revision,
            BatchSequence = invalidTimestamp ? (object)"1" : 1,
            Observations = invalidTimestamp ? [new { ReceivedTimestamp = "yesterday" }] : Array.Empty<object>(),
        }, Ct);

        var failure = await Assert.ThrowsAsync<MoavSubscriptionException>(() => handle.Completion.WaitAsync(KestrelGateway.HangGuard, Ct));
        Assert.Equal(MoavSubscriptionException.ProtocolErrorCode, failure.Code);
        Assert.Equal(handle.SubscriptionId, failure.SubscriptionId);
        Assert.Equal(ConnectionStatus.Connected, client.Status);
        Assert.Equal(SubscriptionStatus.Faulted, handle.Status);
        await Eventually.TrueAsync(() => Probe.SubscriptionCount == 0, "malformed registration released");
    }

    [Fact]
    public async Task A_non_closing_gap_releases_the_registration_even_if_logging_fails()
    {
        await using var client = new CommunicationClient(gateway.Options(), logger: new BrokenSink());
        await client.ConnectAsync(Ct);
        await using var handle = await client.SubscribeSignalsAsync([LevelA], null, Ct);
        var ack = faults.Accepted!;
        var gap = new DeliveryGap(ack.GatewaySessionId, ack.Generation, ack.SubscriptionId, ack.Revision, 0, 1, "queueOverflow", Closed: false);
        await faults.Caller!.SendAsync(HubNames.DeliveryGap, gap, Ct);

        var failure = await Assert.ThrowsAsync<MoavSubscriptionException>(() => handle.Completion.WaitAsync(KestrelGateway.HangGuard, Ct));
        Assert.Equal(MoavSubscriptionException.ProtocolErrorCode, failure.Code);
        await Eventually.TrueAsync(() => client.ActiveSubscriptionCount == 0 && Probe.SubscriptionCount == 0
            && Probe.InterestedStreamCount == 0 && Probe.ActiveDeliveryLoops == 0, "gap registration released");
        Assert.Equal(1, faults.UnsubscribeInvocations);
    }

    [Fact]
    public async Task A_closing_gap_during_initialization_survives_interruption()
    {
        faults.HoldSnapshot = true;
        await using var client = gateway.CreateSdkClient();
        await client.ConnectAsync(Ct);
        var gap = new DeliveryGap("synthetic", 1, "pending", 1, 0, 7, "queueOverflow", Closed: true);
        client.SnapshotWaitForTests = handle =>
        {
            Assert.True(handle.OnGap(gap));
            handle.Interrupt(new MoavConnectionException("Synthetic transport interruption"));
            return Task.CompletedTask;
        };

        var options = new SignalSubscriptionOptions { SubscriptionId = "pending", IncludeSnapshot = true };
        var error = await Assert.ThrowsAsync<MoavSubscriptionException>(() => client.SubscribeSignalsAsync([LevelA], options, Ct));
        Assert.Equal(MoavSubscriptionException.DeliveryGapCode, error.Code);
        Assert.Equal(gap, error.Gap);
        await Eventually.TrueAsync(() => client.ActiveSubscriptionCount == 0, "closed reservation released");
    }

    [Fact]
    public async Task A_delayed_snapshot_failure_cannot_release_a_replacement_after_reconnect()
    {
        await using var client = gateway.CreateSdkClient();
        await client.ConnectAsync(Ct);
        var options = new SignalSubscriptionOptions { SubscriptionId = "reuse", IncludeSnapshot = true };
        var waiting = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var resume = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        client.SnapshotWaitForTests = async _ =>
        {
            waiting.TrySetResult();
            await resume.Task.WaitAsync(KestrelGateway.HangGuard, Ct);
            throw new MoavConnectionException("Delayed snapshot failure");
        };
        var original = client.SubscribeSignalsAsync([LevelA], options, Ct);
        await waiting.Task.WaitAsync(KestrelGateway.HangGuard, Ct);
        client.SnapshotWaitForTests = null;
        var before = gateway.HubConnectionsAccepted;
        gateway.AbortHubConnections();
        await Eventually.TrueAsync(() => gateway.HubConnectionsAccepted > before && client.Status == ConnectionStatus.Connected, "verified reconnect");

        var reserved = client.ActiveSubscriptionCount;
        var replacement = client.SubscribeSignalsAsync([LevelA], options, Ct);
        resume.TrySetResult();
        await Assert.ThrowsAsync<MoavConnectionException>(() => original);
        await using var renewed = await replacement.WaitAsync(KestrelGateway.HangGuard, Ct);
        Assert.Equal(1, reserved);
        Assert.Equal(0, faults.UnsubscribeInvocations);
        Assert.Equal(1, Probe.SubscriptionCount);
        Assert.Equal(SubscriptionStatus.Live, renewed.Status);
    }

    [Fact]
    public async Task A_rejection_must_wait_for_an_earlier_accepted_event_and_release_it()
    {
        await using var client = gateway.CreateSdkClient();
        await client.ConnectAsync(Ct);
        var result = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        client.BeforeAckDispatchForTests = () => result.Task.WaitAsync(KestrelGateway.HangGuard, Ct);
        client.SubscribeResultForTests = () => result.TrySetResult();
        faults.RewriteSubscribeResult = ack => ack with { Accepted = false };

        var error = await Assert.ThrowsAsync<MoavSubscriptionException>(() =>
            client.SubscribeSignalsAsync([LevelA], new SignalSubscriptionOptions { SubscriptionId = "late" }, Ct));

        Assert.Equal(MoavSubscriptionException.ProtocolErrorCode, error.Code);
        await Eventually.TrueAsync(() => Probe.SubscriptionCount == 0 && client.ActiveSubscriptionCount == 0, "the contradictory registration to be released");
        Assert.Equal(1, faults.UnsubscribeInvocations);
    }

    [Fact]
    public async Task A_failed_unsubscribe_is_retried_until_the_gateway_releases_the_subscription()
    {
        await using var client = new CommunicationClient(gateway.Options(), logger: new BrokenSink());
        await client.ConnectAsync(Ct);
        var subscription = await client.SubscribeSignalsAsync([LevelA], new SignalSubscriptionOptions { SubscriptionId = "sticky" }, Ct);
        faults.FailNextUnsubscribe(1);

        var unsubscribe = client.UnsubscribeAsync(subscription, Ct);

        // The first invocation failed: the release is not proven, so the ID stays reserved and the gateway still holds it.
        await Eventually.TrueAsync(() => faults.UnsubscribeInvocations >= 1, "the first unsubscribe");
        if (faults.UnsubscribeInvocations == 1)
        {
            Assert.False(unsubscribe.IsCompleted);
            Assert.Equal(1, client.ActiveSubscriptionCount);
        }

        await unsubscribe.WaitAsync(KestrelGateway.HangGuard, Ct);

        Assert.Equal(2, faults.UnsubscribeInvocations);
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
        faults.RewriteSubscribeResult = ack => ack with { Revision = ack.Revision + 1 };

        var error = await Assert.ThrowsAsync<MoavSubscriptionException>(() => client.SubscribeSignalsAsync([LevelA], new SignalSubscriptionOptions { SubscriptionId = "odd" }, Ct));

        Assert.Equal(MoavSubscriptionException.ProtocolErrorCode, error.Code);
        Assert.Contains("revision", error.Message, StringComparison.Ordinal);
        await Eventually.TrueAsync(
            () => Probe.SubscriptionCount == 0 && Probe.ActiveDeliveryLoops == 0 && client.ActiveSubscriptionCount == 0,
            $"the subscription to be released ({Probe})");
        Assert.Equal(1, Probe.ConnectionCount);

        faults.RewriteSubscribeResult = null;
        await using var renewed = await client.SubscribeSignalsAsync([LevelA], new SignalSubscriptionOptions { SubscriptionId = "odd" }, Ct);
        Assert.Equal(SubscriptionStatus.Live, renewed.Status);
    }

    [Fact]
    public async Task A_reservation_that_waits_through_a_reconnect_subscribes_on_the_current_connection()
    {
        await using var client = gateway.CreateSdkClient();
        await client.ConnectAsync(Ct);
        var options = new SignalSubscriptionOptions { SubscriptionId = "same" };
        var first = await client.SubscribeSignalsAsync([LevelA], options, Ct);

        // Its release keeps failing, so the ID stays reserved and the next subscribe with that ID waits.
        faults.FailNextUnsubscribe(1000);
        var disposing = first.DisposeAsync().AsTask();
        await Eventually.TrueAsync(() => faults.UnsubscribeInvocations >= 1, "the first, failing, unsubscribe");
        var second = client.SubscribeSignalsAsync([LevelA], options, Ct);
        await Task.Delay(TimeSpan.FromMilliseconds(200), Ct);
        Assert.False(second.IsCompleted);

        // The reconnect ends the first registration with the old connection, which frees the ID.
        gateway.AbortHubConnections();
        await using var renewed = await second.WaitAsync(KestrelGateway.HangGuard, Ct);
        faults.FailNextUnsubscribe(0);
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
    public async Task A_result_with_different_effective_delivery_is_a_protocol_error_and_is_released()
    {
        await using var client = gateway.CreateSdkClient();
        await client.ConnectAsync(Ct);
        faults.RewriteSubscribeResult = ack => ack with { Effective = ack.Effective! with { Delivery = DeliveryMode.EveryObservation, IntervalMs = 999 } };

        var error = await Assert.ThrowsAsync<MoavSubscriptionException>(() => client.SubscribeSignalsAsync([LevelA], new SignalSubscriptionOptions { Delivery = DeliveryMode.Latest }, Ct));

        Assert.Equal(MoavSubscriptionException.ProtocolErrorCode, error.Code);
        Assert.Contains("effective", error.Message, StringComparison.Ordinal);
        await Eventually.TrueAsync(
            () => Probe.SubscriptionCount == 0 && Probe.ActiveDeliveryLoops == 0 && client.ActiveSubscriptionCount == 0,
            $"the subscription to be released ({Probe})");
        Assert.Equal(1, Probe.ConnectionCount);
    }
}
