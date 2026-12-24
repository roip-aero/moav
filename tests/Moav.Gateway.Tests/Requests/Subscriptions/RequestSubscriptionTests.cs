using System.Diagnostics.Metrics;
using System.Text.Json;
using System.Threading.Channels;
using Microsoft.AspNetCore.SignalR.Client;
using Microsoft.Extensions.DependencyInjection;
using Moav.Application.Requests.Notifications;
using Moav.Contracts.Errors;
using Moav.Contracts.Identity;
using Moav.Contracts.Requests;
using Moav.Contracts.Subscriptions;
using Moav.Gateway.Tests.Requests.Hosting;
using static Moav.Gateway.Tests.Requests.Hosting.RequestHostFactory;

namespace Moav.Gateway.Tests.Requests.Subscriptions;

public sealed class RequestSubscriptionTests
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Fact]
    public async Task ClientsReceiveOnlyMatchingCommittedRevisions()
    {
        using var directory = new LedgerDirectory();
        await using var host = RequestHostFactory.Create(directory);
        using var client = await host.StartAsync();
        await using var first = await Watcher.ConnectAsync(host);
        await using var second = await Watcher.ConnectAsync(host);
        Assert.True((await first.SubscribeAsync(new("by-correlation", CorrelationIds: ["mine"]))).Accepted);
        Assert.True((await second.SubscribeAsync(new("all", All: true))).Accepted);

        var mine = await SubmitAsync(client, Submission("a", change: s => s["correlationId"] = "mine"));
        var other = await SubmitAsync(client, Submission("b", change: s => s["correlationId"] = "other"));

        var seen = new List<JsonElement>();
        while (!seen.Any(e => e.GetProperty("status").GetString() == "succeeded"))
        {
            var changed = await first.NextChangeAsync();
            seen.Add(changed);
            var detail = await GetAsync(client, "requests/" + mine);
            Assert.True(long.Parse((string)detail["revision"]!, System.Globalization.CultureInfo.InvariantCulture) >=
                long.Parse(changed.GetProperty("revision").GetString()!, System.Globalization.CultureInfo.InvariantCulture));
        }

        Assert.All(seen, changed =>
        {
            Assert.Equal(mine, changed.GetProperty("requestId").GetString());
            Assert.Equal("mine", changed.GetProperty("correlationId").GetString());
            Assert.Equal("a.acknowledge", changed.GetProperty("operationId").GetString());
            Assert.Equal("by-correlation", changed.GetProperty("subscriptionId").GetString());
            Assert.True(changed.TryGetProperty("timestamp", out _));
            Assert.False(changed.TryGetProperty("input", out _));
            Assert.False(changed.TryGetProperty("result", out _));
            Assert.False(changed.TryGetProperty("outcome", out _));
        });
        Assert.True(seen[^1].GetProperty("hasResult").GetBoolean());

        var completed = new HashSet<string>(StringComparer.Ordinal);
        while (completed.Count < 2)
        {
            var changed = await second.NextChangeAsync();
            if (changed.GetProperty("status").GetString() == "succeeded")
            {
                completed.Add(changed.GetProperty("requestId").GetString()!);
            }
        }

        Assert.Equal(new[] { mine, other }.Order(), completed.Order());
    }

    [Fact]
    public async Task RequestIdFilterReportsProgress()
    {
        using var directory = new LedgerDirectory();
        await using var host = RequestHostFactory.Create(directory);
        using var client = await host.StartAsync();
        await using var watcher = await Watcher.ConnectAsync(host);
        var blocker = await SubmitAsync(client, Steps("blocker", 1, 2000));
        var id = await SubmitAsync(client, Steps("watched", 2, 500));
        Assert.True((await watcher.SubscribeAsync(new("one", RequestIds: [id]))).Accepted);

        JsonElement changed;
        var progress = false;
        do
        {
            changed = await watcher.NextChangeAsync();
            Assert.Equal(id, changed.GetProperty("requestId").GetString());
            progress |= changed.TryGetProperty("progress", out var value) && value.ValueKind == JsonValueKind.Object;
        }
        while (changed.GetProperty("status").GetString() != "succeeded");

        Assert.True(progress);
        Assert.NotEqual(blocker, id);
    }

    [Fact]
    public async Task FiltersAreValidatedAtomicallyAndIdentitiesAreSharedPerConnection()
    {
        using var directory = new LedgerDirectory();
        await using var host = RequestHostFactory.Create(
            directory, operations: true,
            ("Requests:MaxSubscriptionsPerConnection", "2"), ("Requests:MaxFilterIdsPerConnection", "3"));
        using var client = await host.StartAsync();
        await using var watcher = await Watcher.ConnectAsync(host);

        SubscribeRequestsRequest[] invalid =
        [
            new("x"),
            new("x", RequestIds: []),
            new("x", RequestIds: ["a"], All: true),
            new("x", RequestIds: ["a"], CorrelationIds: ["b"]),
            new("x", RequestIds: ["a", ""]),
            new("x", CorrelationIds: [new string('c', 257)]),
            new(" ", All: true),
        ];
        foreach (var request in invalid)
        {
            var rejected = await watcher.SubscribeAsync(request);
            Assert.False(rejected.Accepted);
            Assert.Equal(ErrorCodes.ValidationFailed, rejected.Error!.Code);
        }

        Assert.Equal(0, Broker(host).Count);
        Assert.True((await watcher.SubscribeAsync(new("x", RequestIds: ["a", "b"]))).Accepted);
        Assert.Equal(ErrorCodes.DuplicateSubscription, (await watcher.SubscribeAsync(new("x", All: true))).Error!.Code);
        Assert.Equal(ErrorCodes.LimitExceeded, (await watcher.SubscribeAsync(new("y", CorrelationIds: ["c", "d"]))).Error!.Code);
        Assert.True((await watcher.SubscribeAsync(new("y", All: true))).Accepted);
        Assert.Equal(ErrorCodes.LimitExceeded, (await watcher.SubscribeAsync(new("z", All: true))).Error!.Code);

        // One identity space for every kind of subscription.
        var signals = new SubscribeSignalsRequest("x", [new StreamKey("demo.uav-a", "unit-a", "a.level")]);
        var duplicate = await Assert.ThrowsAsync<Microsoft.AspNetCore.SignalR.HubException>(
            () => watcher.Connection.InvokeAsync<SubscriptionAck>(HubNames.SubscribeSignals, signals, Token));
        Assert.Contains(ErrorCodes.DuplicateSubscription, duplicate.Message, StringComparison.Ordinal);
        Assert.True((await watcher.Connection.InvokeAsync<bool>(HubNames.Unsubscribe, "x", Token)));
        Assert.True((await watcher.Connection.InvokeAsync<SubscriptionAck>(HubNames.SubscribeSignals, signals, Token)).Accepted);
        Assert.Equal(ErrorCodes.DuplicateSubscription, (await watcher.SubscribeAsync(new("x", All: true))).Error!.Code);
    }

    [Fact]
    public async Task UnsubscribeAndDisconnectReleaseRegistrations()
    {
        using var directory = new LedgerDirectory();
        await using var host = RequestHostFactory.Create(directory);
        await host.WaitUntilReadyAsync();
        var watcher = await Watcher.ConnectAsync(host);
        await watcher.SubscribeAsync(new("one", All: true));
        await watcher.SubscribeAsync(new("two", All: true));
        Assert.Equal(2, Broker(host).Count);

        Assert.True(await watcher.Connection.InvokeAsync<bool>(HubNames.Unsubscribe, "one", Token));
        Assert.False(await watcher.Connection.InvokeAsync<bool>(HubNames.Unsubscribe, "one", Token));
        Assert.Equal(1, Broker(host).Count);

        await watcher.DisposeAsync();
        await Eventually.TrueAsync(
            () => Broker(host).Count == 0 && host.Dispatcher.ActiveDeliveryLoops == 0, "registrations released");
    }

    [Fact]
    public async Task BlockedConsumerLosesExplicitlyWithoutStallingExecutionOrOtherSubscribers()
    {
        using var directory = new LedgerDirectory();
        await using var host = RequestHostFactory.Create(
            directory, operations: true,
            ("Requests:NotificationQueueCapacity", "8"), ("Provider:CatalogPath", directory.CatalogWithTelemetry()));
        using var client = await host.StartAsync();
        var blocked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        host.Dispatcher.SendHookForTests = (name, subscription) =>
        {
            if (name != HubNames.RequestChanged || subscription != "slow")
            {
                return Task.CompletedTask;
            }

            blocked.TrySetResult();
            return release.Task;
        };
        await using var slow = await Watcher.ConnectAsync(host);
        await using var fast = await Watcher.ConnectAsync(host);
        await slow.SubscribeAsync(new("slow", All: true));
        await fast.SubscribeAsync(new("fast", All: true));

        var ids = new List<string>();
        for (var i = 0; i < 6; i++)
        {
            ids.Add(await SubmitAsync(client, Submission($"k{i}")));
            await UntilStatusAsync(client, ids[^1], "succeeded");
            var changed = await fast.NextChangeAsync();
            while (changed.GetProperty("status").GetString() != "succeeded")
            {
                changed = await fast.NextChangeAsync();
            }
        }

        await blocked.Task.WaitAsync(ProviderGatewayFactory.HangGuard, Token);
        release.SetResult();

        var gap = await slow.Gaps.ReadAsync(Token).AsTask().WaitAsync(ProviderGatewayFactory.HangGuard, Token);
        Assert.Equal("slow", gap.SubscriptionId);
        Assert.Equal("queueOverflow", gap.Reason);
        Assert.True(gap.Closed);
        Assert.True(gap.Lost > 0);
        await Eventually.TrueAsync(() => Broker(host).Count == 1, "the lost subscription to be released");

        // Reconciliation is REST: every missed outcome is still authoritative.
        var page = await GetAsync(client, "requests?status=succeeded");
        Assert.Equal(ids.Order(), page["items"]!.AsArray().Select(item => (string)item!["requestId"]!).Order());

        // Live signal delivery on the same connection still works, and the ID can be reused.
        Assert.True((await slow.SubscribeAsync(new("slow", All: true))).Accepted);
        var signals = new SubscribeSignalsRequest("signals", [new StreamKey("demo.uav-a", "unit-a", "a.level")]);
        var batch = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        slow.Connection.On<JsonElement>(HubNames.SignalBatch, _ => batch.TrySetResult());
        var ack = await slow.Connection.InvokeAsync<SubscriptionAck>(HubNames.SubscribeSignals, signals, Token);
        Assert.True(ack.Accepted, string.Join(",", ack.Rejections.Select(r => r.Code)));
        await batch.Task.WaitAsync(ProviderGatewayFactory.HangGuard, Token);
    }

    [Fact]
    public async Task MetricsDistinguishRequestOutcomesWithoutHighCardinalityLabels()
    {
        using var directory = new LedgerDirectory();
        await using var host = RequestHostFactory.Create(directory);
        using var client = await host.StartAsync();
        var factory = host.Services.GetRequiredService<IMeterFactory>();
        var counts = new System.Collections.Concurrent.ConcurrentDictionary<string, int>(StringComparer.Ordinal);
        var labels = new System.Collections.Concurrent.ConcurrentBag<string>();
        using var listener = new MeterListener();
        listener.InstrumentPublished = (instrument, current) =>
        {
            if (instrument.Meter.Name == "Moav.Gateway.Requests" && instrument.Meter.Scope == factory)
            {
                current.EnableMeasurementEvents(instrument);
            }
        };
        void Record(Instrument instrument, ReadOnlySpan<KeyValuePair<string, object?>> tags)
        {
            counts.AddOrUpdate(instrument.Name, 1, (_, value) => value + 1);
            foreach (var tag in tags)
            {
                labels.Add(tag.Key);
            }
        }

        listener.SetMeasurementEventCallback<long>((instrument, _, tags, _) => Record(instrument, tags));
        listener.SetMeasurementEventCallback<double>((instrument, _, tags, _) => Record(instrument, tags));
        listener.Start();

        var ok = await SubmitAsync(client, Submission("ok"));
        await UntilStatusAsync(client, ok, "succeeded");
        var late = await SubmitAsync(client, Steps("late", 2, 10_000, s => s["timeoutMs"] = 100));
        await UntilStatusAsync(client, late, "timedOut");
        using var rejected = await PostAsync(client, Submission("bad", "a.unknown"));

        await Eventually.TrueAsync(
            () => counts.GetValueOrDefault("moav.gateway.requests.accepted") == 2 &&
                counts.GetValueOrDefault("moav.gateway.requests.duration") == 2 &&
                counts.GetValueOrDefault("moav.gateway.requests.timed_out") == 1 &&
                counts.GetValueOrDefault("moav.gateway.requests.rejected") == 1,
            "request metrics");
        Assert.Equal(0, counts.GetValueOrDefault("moav.gateway.requests.indeterminate"));
        Assert.All(labels, label => Assert.Equal("status", label));
    }

    [Fact]
    public void BrokerNeverBlocksAndSealsAnOverflowingSubscription()
    {
        var broker = new RequestNotificationBroker();
        var subscription = broker.Subscribe(new RequestNotificationFilter(All: true), capacity: 2);
        for (var revision = 1; revision <= 5; revision++)
        {
            broker.Publish(new RequestNotification(
                "req-1", "a.acknowledge", null,
                new RequestEvent("req-1", revision, RequestStatus.Running, DateTimeOffset.UnixEpoch, false)));
        }

        Assert.True(subscription.Overflowed);
        Assert.Equal(5, subscription.Seal());
        Assert.False(subscription.TryRead(out _));
    }

    private static RequestNotificationBroker Broker(RequestHostFactory host) =>
        host.Services.GetRequiredService<RequestNotificationBroker>();

    private sealed class Watcher : IAsyncDisposable
    {
        private readonly Channel<JsonElement> changes = Channel.CreateUnbounded<JsonElement>();
        private readonly Channel<DeliveryGap> gaps = Channel.CreateUnbounded<DeliveryGap>();

        private Watcher(HubConnection connection)
        {
            Connection = connection;
            connection.On<JsonElement>(HubNames.RequestChanged, changed => changes.Writer.TryWrite(changed.Clone()));
            connection.On<DeliveryGap>(HubNames.DeliveryGap, gap => gaps.Writer.TryWrite(gap));
        }

        public HubConnection Connection { get; }

        public ChannelReader<DeliveryGap> Gaps => gaps.Reader;

        public static async Task<Watcher> ConnectAsync(RequestHostFactory host)
        {
            var watcher = new Watcher(host.CreateHubConnection());
            await watcher.Connection.StartAsync(Token);
            return watcher;
        }

        public Task<RequestSubscriptionAck> SubscribeAsync(SubscribeRequestsRequest request) =>
            Connection.InvokeAsync<RequestSubscriptionAck>(HubNames.SubscribeRequests, request, Token);

        public async Task<JsonElement> NextChangeAsync() =>
            await changes.Reader.ReadAsync(Token).AsTask().WaitAsync(ProviderGatewayFactory.HangGuard, Token);

        public ValueTask DisposeAsync() => Connection.DisposeAsync();
    }
}
