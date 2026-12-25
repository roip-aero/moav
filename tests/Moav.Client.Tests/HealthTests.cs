using System.Collections.Concurrent;
using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.SignalR;
using Microsoft.Extensions.Logging;
using Moav.Contracts.Identity;
using Moav.Contracts.Serialization;
using Moav.Contracts.Subscriptions;
using Moav.Contracts.System;

namespace Moav.Client.Tests;

public sealed class HealthTests
{
    private static string Fixture(string name) =>
        File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Fixtures", "health", name));

    private static CommunicationClient Offline(HttpClient http) =>
        new(new() { BaseAddress = new Uri("http://localhost") }, http);

    [Fact]
    public async Task ReadsSharedFixturesAndToleratesUnknownFields()
    {
        var token = TestContext.Current.CancellationToken;
        using var handler = new FakeHandler((request, _) => FakeHandler.Json(HttpStatusCode.OK,
            Fixture(request.RequestUri!.Segments[^1] + ".json")));
        using var http = new HttpClient(handler);
        await using ICommunicationClient client = Offline(http);

        var health = await client.GetSystemHealthAsync(token);
        Assert.Equal("degraded", health.Status);
        Assert.Equal(new ComponentHealth("degraded", "healthy", "healthy"), health.Components);
        Assert.Equal(2, health.Sources.Count);
        Assert.Null(health.Sources[0].ReasonCode);
        Assert.Equal("SAMPLE_LINK_LOST", health.Sources[1].ReasonCode);
        Assert.Equal(new DateTimeOffset(2026, 1, 1, 10, 5, 0, TimeSpan.Zero), health.Sources[1].ChangedAt);

        var provider = await client.GetProviderStatusAsync(token);
        Assert.Equal("sample-adapter-1", provider.AdapterInstanceId);
        Assert.Equal("sample.source-1", Assert.Single(provider.Sources).ProviderId);

        var diagnostics = await client.GetSystemDiagnosticsAsync(token);
        Assert.Equal(9007199254740993, diagnostics.Gateway.Accepted);
        Assert.Equal(117, Assert.Single(diagnostics.Sources).Emitted);

        Assert.Equal(["/api/v1/system/health", "/api/v1/system/provider", "/api/v1/system/diagnostics"],
            handler.Requests.Select(request => request.Uri.AbsolutePath));
    }

    [Fact]
    public async Task RejectsTheSharedInvalidBodies()
    {
        var token = TestContext.Current.CancellationToken;
        foreach (var item in JsonElement.Parse(Fixture("invalid.json")).EnumerateArray())
        {
            using var handler = new FakeHandler((_, _) => FakeHandler.Json(HttpStatusCode.OK, item.GetProperty("body").GetRawText()));
            using var http = new HttpClient(handler);
            await using ICommunicationClient client = Offline(http);
            var error = await Record.ExceptionAsync(() => item.GetProperty("kind").GetString() switch
            {
                "health" => client.GetSystemHealthAsync(token),
                "provider" => client.GetProviderStatusAsync(token),
                _ => (Task)client.GetSystemDiagnosticsAsync(token),
            });
            Assert.True(error is MoavConnectionException, $"{item.GetProperty("name")}: {error?.GetType().Name ?? "accepted"}");
        }
    }

    [Fact]
    public async Task SubscribingNeedsAConnection()
    {
        using var http = new HttpClient(new FakeHandler((_, _) => FakeHandler.Json(HttpStatusCode.OK, "{}")));
        await using var client = Offline(http);
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            client.SubscribeHealthAsync((_, _) => Task.CompletedTask, TestContext.Current.CancellationToken));
        Assert.Equal(0, client.ActiveSubscriptionCount);
    }

    [Fact]
    public async Task HandlesAreIndependentAndDisposalLeavesNoRegistration()
    {
        var token = TestContext.Current.CancellationToken;
        await using var gateway = new KestrelGateway();
        await gateway.InitializeAsync();
        var client = gateway.CreateSdkClient();
        await client.ConnectAsync(token);
        var first = new ConcurrentQueue<SystemHealth>();
        var second = new ConcurrentQueue<SystemHealth>();
        var one = await client.SubscribeHealthAsync(Collect(first), token);
        var two = await client.SubscribeHealthAsync(Collect(second), token);
        var signal = (await client.GetSignalsAsync(limit: 1, cancellationToken: token)).Items[0];
        var entity = (await client.GetEntitiesAsync(signal.ProviderId, cancellationToken: token)).Items[0];
        await using var signals = await client.SubscribeSignalsAsync(
            [new StreamKey(signal.ProviderId, entity.Id, signal.Id)], cancellationToken: token);
        await Eventually.TrueAsync(() => !first.IsEmpty && !second.IsEmpty, "initial health");
        Assert.Equal(SubscriptionStatus.Live, one.Status);
        Assert.NotNull(one.Current);
        Assert.Equal(3, client.ActiveSubscriptionCount);
        Assert.Equal(3, gateway.Probe.ActiveDeliveryLoops);

        await one.UnsubscribeAsync(token);
        await one.DisposeAsync();
        Assert.Equal(SubscriptionStatus.Closed, one.Status);
        await one.Completion;
        await Eventually.TrueAsync(() => gateway.Probe.ActiveDeliveryLoops == 2, "one health loop released");
        Assert.Equal(SubscriptionStatus.Live, two.Status);
        await using (var batches = signals.ReadAllAsync(token).GetAsyncEnumerator(token))
        {
            Assert.True(await batches.MoveNextAsync());
        }

        await client.DisposeAsync();
        Assert.Equal(SubscriptionStatus.Closed, two.Status);
        await two.Completion;
        await Eventually.TrueAsync(() => gateway.Probe.IsEmpty, "no registrations: " + gateway.Probe);
    }

    [Fact]
    public async Task CancelledSubscribeLeavesNoRegistration()
    {
        var token = TestContext.Current.CancellationToken;
        var faults = new HubSeams();
        await using var gateway = new KestrelGateway(faults);
        await gateway.InitializeAsync();
        await using var client = gateway.CreateSdkClient();
        await client.ConnectAsync(token);
        await using var kept = await client.SubscribeHealthAsync((_, _) => Task.CompletedTask, token);
        using var cancelled = CancellationTokenSource.CreateLinkedTokenSource(token);
        faults.AfterHealthRegistration = cancelled.CancelAsync;
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            client.SubscribeHealthAsync((_, _) => Task.CompletedTask, cancelled.Token));
        await Eventually.TrueAsync(() => gateway.Probe.ActiveDeliveryLoops == 1 && client.ActiveSubscriptionCount == 1,
            "cancelled registration released");
        Assert.Equal(SubscriptionStatus.Live, kept.Status);
    }

    [Fact]
    public async Task SlowAndThrowingCallbacksAreIsolatedAndOnlyTheLatestStateWaits()
    {
        var token = TestContext.Current.CancellationToken;
        var faults = new HubSeams();
        await using var gateway = new KestrelGateway(faults);
        await gateway.InitializeAsync();
        var client = gateway.CreateSdkClient();
        await client.ConnectAsync(token);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var slow = new ConcurrentQueue<SystemHealth>();
        var thrown = 0;
        var healthy = new ConcurrentQueue<SystemHealth>();
        await using var blocked = await client.SubscribeHealthAsync(async (health, _) =>
        {
            slow.Enqueue(health);
            await release.Task;
        }, token);
        await using var throwing = await client.SubscribeHealthAsync((_, _) =>
        {
            Interlocked.Increment(ref thrown);
            throw new InvalidOperationException("consumer failure");
        }, token);
        await using var observer = await client.SubscribeHealthAsync(Collect(healthy), token);
        await Eventually.TrueAsync(() => slow.Count == 1 && thrown == 1 && healthy.Count == 1, "initial health");

        var baseline = healthy.Single();
        for (var step = 1; step <= 20; step++)
        {
            var next = baseline with { Status = "step-" + step };
            foreach (var registration in faults.HealthRegistrations)
            {
                await registration.SendAsync(next, token);
            }

            // The same state again is not a change.
            await faults.HealthRegistrations.Last().SendAsync(next, token);
            await Eventually.TrueAsync(() => healthy.Last().Status == next.Status && thrown == step + 1, next.Status);
        }

        Assert.Equal(21, healthy.Count);
        Assert.Single(slow);
        release.SetResult();
        await Eventually.TrueAsync(() => slow.Count == 2, "latest state after the slow callback");
        Assert.Equal("step-20", slow.Last().Status);
        Assert.Equal("step-20", blocked.Current!.Status);
        Assert.Equal(SubscriptionStatus.Live, throwing.Status);
        await client.DisposeAsync();
    }

    private sealed class CallbackLog : ILogger<CommunicationClient>
    {
        public TaskCompletionSource<Exception> Failure { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            if (exception is not null)
            {
                Failure.TrySetResult(exception);
            }
        }
    }

    [Fact]
    public async Task DisposalReportsThrowingCancellationRegistration()
    {
        var token = TestContext.Current.CancellationToken;
        await using var gateway = new KestrelGateway(new HubSeams());
        await gateway.InitializeAsync();
        var log = new CallbackLog();
        await using var client = new CommunicationClient(gateway.Options(), logger: log);
        await client.ConnectAsync(token);
        var registered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var error = new InvalidOperationException("Synthetic cancellation failure");
        await using var handle = await client.SubscribeHealthAsync((_, stopped) =>
        {
            stopped.Register(() => throw error);
            registered.TrySetResult();
            return Task.CompletedTask;
        }, token);
        await registered.Task.WaitAsync(KestrelGateway.HangGuard, token);
        await handle.DisposeAsync();
        Assert.Equal(SubscriptionStatus.Closed, handle.Status);
        var reported = await log.Failure.Task.WaitAsync(TimeSpan.FromSeconds(5), token);
        Assert.Same(error, reported.GetBaseException());
    }

    [Fact]
    public async Task ACallbackThatNeverReturnsDoesNotBlockDisposal()
    {
        var token = TestContext.Current.CancellationToken;
        await using var gateway = new KestrelGateway();
        await gateway.InitializeAsync();
        var client = gateway.CreateSdkClient();
        await client.ConnectAsync(token);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var never = new TaskCompletionSource();
        var handle = await client.SubscribeHealthAsync((_, _) =>
        {
            entered.TrySetResult();
            return never.Task;
        }, token);
        await entered.Task.WaitAsync(KestrelGateway.HangGuard, token);
        await handle.DisposeAsync().AsTask().WaitAsync(KestrelGateway.HangGuard, token);
        await client.DisposeAsync().AsTask().WaitAsync(KestrelGateway.HangGuard, token);
        await Eventually.TrueAsync(() => gateway.Probe.IsEmpty, "no registrations: " + gateway.Probe);
    }

    [Fact]
    public async Task ReconnectRestoresEachHandleWithoutRepeatingAnUnchangedState()
    {
        var token = TestContext.Current.CancellationToken;
        await using var gateway = new KestrelGateway();
        await gateway.InitializeAsync();
        using var rest = new RewritingHealth();
        using var http = new HttpClient(rest);
        await using var client = new CommunicationClient(gateway.Options(), http);
        await client.ConnectAsync(token);
        var first = new ConcurrentQueue<SystemHealth>();
        var second = new ConcurrentQueue<SystemHealth>();
        await using var one = await client.SubscribeHealthAsync(Collect(first), token);
        await using var two = await client.SubscribeHealthAsync(Collect(second), token);
        await Eventually.TrueAsync(() => first.Count == 1 && second.Count == 1, "initial health");
        Assert.Equal(0, rest.Reads);

        gateway.AbortHubConnections();
        await Eventually.TrueAsync(() => rest.Reads >= 2 && gateway.Probe.ActiveDeliveryLoops == 2
            && one.Status == SubscriptionStatus.Live && two.Status == SubscriptionStatus.Live, "both restored");
        Assert.Single(first);
        Assert.Single(second);
    }

    [Fact]
    public async Task RestoredHandleTakesItsStateFromRest()
    {
        var token = TestContext.Current.CancellationToken;
        var faults = new HubSeams();
        await using var gateway = new KestrelGateway(faults);
        await gateway.InitializeAsync();
        using var rest = new RewritingHealth { Status = "from-rest" };
        using var http = new HttpClient(rest);
        await using var client = new CommunicationClient(gateway.Options(), http);
        await client.ConnectAsync(token);
        var seen = new ConcurrentQueue<SystemHealth>();
        await using var handle = await client.SubscribeHealthAsync(Collect(seen), token);
        await Eventually.TrueAsync(() => !seen.IsEmpty, "initial health");

        // The restored registration sends nothing, so only REST can supply the state.
        faults.SilenceHealth = true;
        gateway.AbortHubConnections();
        await Eventually.TrueAsync(() => seen.Count == 2 && handle.Status == SubscriptionStatus.Live, "reconciled through REST");
        Assert.Equal("from-rest", seen.Last().Status);
    }

    [Fact]
    public async Task AMalformedEventFaultsOnlyItsHandle()
    {
        var token = TestContext.Current.CancellationToken;
        var faults = new HubSeams();
        await using var gateway = new KestrelGateway(faults);
        await gateway.InitializeAsync();
        await using var client = gateway.CreateSdkClient();
        await client.ConnectAsync(token);
        await using var broken = await client.SubscribeHealthAsync((_, _) => Task.CompletedTask, token);
        await using var kept = await client.SubscribeHealthAsync((_, _) => Task.CompletedTask, token);
        var registration = faults.HealthRegistrations.First();
        var envelope = JsonNode.Parse(Fixture("health-changed.json"))!;
        envelope["subscriptionId"] = registration.Ack.SubscriptionId;
        envelope["health"] = new JsonObject { ["status"] = "healthy" };
        await registration.Caller.SendAsync(HubNames.HealthChanged, envelope, token);

        var error = await Assert.ThrowsAsync<MoavSubscriptionException>(() => broken.Completion.WaitAsync(KestrelGateway.HangGuard, token));
        Assert.Equal(MoavSubscriptionException.ProtocolErrorCode, error.Code);
        Assert.Equal(SubscriptionStatus.Faulted, broken.Status);
        await Eventually.TrueAsync(() => gateway.Probe.ActiveDeliveryLoops == 1, "faulted handle released");
        Assert.Equal(SubscriptionStatus.Live, kept.Status);
        Assert.Equal(ConnectionStatus.Connected, client.Status);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task InvalidAcknowledgementRejectsEvenEarlyHealth(bool wrongSession)
    {
        var token = TestContext.Current.CancellationToken;
        var faults = new HubSeams
        {
            RewriteHealthAck = ack => wrongSession ? ack with { GatewaySessionId = "other" } : ack with { Generation = 0 },
        };
        await using var gateway = new KestrelGateway(faults);
        await gateway.InitializeAsync();
        await using var client = gateway.CreateSdkClient();
        await client.ConnectAsync(token);
        var seen = new ConcurrentQueue<SystemHealth>();
        await Assert.ThrowsAsync<MoavSubscriptionException>(() => client.SubscribeHealthAsync(Collect(seen), token));
        Assert.Empty(seen);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task StaleHealthCannotReplaceCurrentState(bool wrongSession)
    {
        var token = TestContext.Current.CancellationToken;
        var faults = new HubSeams();
        await using var gateway = new KestrelGateway(faults);
        await gateway.InitializeAsync();
        await using var client = gateway.CreateSdkClient();
        await client.ConnectAsync(token);
        var seen = new ConcurrentQueue<SystemHealth>();
        await using var handle = await client.SubscribeHealthAsync(Collect(seen), token);
        await Eventually.TrueAsync(() => !seen.IsEmpty, "initial health");
        var registration = faults.HealthRegistrations.Single();
        var ack = registration.Ack;
        var stale = new HealthChanged(wrongSession ? "other" : ack.GatewaySessionId,
            wrongSession ? ack.Generation : ack.Generation + 1, ack.SubscriptionId, seen.First() with { Status = "obsolete" });
        var dropped = client.UnroutedEvents;
        await registration.Caller.SendAsync(HubNames.HealthChanged, stale, token);
        await Eventually.TrueAsync(() => client.UnroutedEvents > dropped || seen.Count > 1, "event processed");
        Assert.Single(seen);
        Assert.Equal(SubscriptionStatus.Live, handle.Status);
    }

    [Fact]
    public async Task ParsesTheSharedHubEnvelope()
    {
        var token = TestContext.Current.CancellationToken;
        var faults = new HubSeams();
        await using var gateway = new KestrelGateway(faults);
        await gateway.InitializeAsync();
        await using var client = gateway.CreateSdkClient();
        await client.ConnectAsync(token);
        var seen = new ConcurrentQueue<SystemHealth>();
        await using var handle = await client.SubscribeHealthAsync(Collect(seen), token);
        await Eventually.TrueAsync(() => !seen.IsEmpty, "initial health");
        var registration = faults.HealthRegistrations.Single();
        var envelope = JsonNode.Parse(Fixture("health-changed.json"))!;
        envelope["subscriptionId"] = registration.Ack.SubscriptionId;
        envelope["gatewaySessionId"] = registration.Ack.GatewaySessionId;
        envelope["generation"] = registration.Ack.Generation.ToString(System.Globalization.CultureInfo.InvariantCulture);
        await registration.Caller.SendAsync(HubNames.HealthChanged, envelope, token);
        await Eventually.TrueAsync(() => seen.Count == 2, "fixture envelope delivered");
        Assert.Empty(seen.Last().Sources);
        Assert.Equal("healthy", seen.Last().Status);
    }

    private static Func<SystemHealth, CancellationToken, Task> Collect(ConcurrentQueue<SystemHealth> into) => (health, _) =>
    {
        into.Enqueue(health);
        return Task.CompletedTask;
    };

    /// <summary>Counts REST health reads and can replace the reported status.</summary>
    private sealed class RewritingHealth() : DelegatingHandler(new SocketsHttpHandler())
    {
        private int reads;

        public int Reads => Volatile.Read(ref reads);

        public string? Status { get; init; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var response = await base.SendAsync(request, cancellationToken);
            if (request.RequestUri!.AbsolutePath != "/api/v1/system/health")
            {
                return response;
            }

            Interlocked.Increment(ref reads);
            if (Status is null)
            {
                return response;
            }

            using (response)
            {
                var health = JsonSerializer.Deserialize<SystemHealth>(await response.Content.ReadAsStringAsync(cancellationToken), MoavJson.Options)!;
                return FakeHandler.Json(HttpStatusCode.OK, JsonSerializer.Serialize(health with { Status = Status }, MoavJson.Options));
            }
        }
    }
}
