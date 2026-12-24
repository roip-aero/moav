using System.Net;
using System.Text.Json;
using Microsoft.AspNetCore.SignalR;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;
using Moav.Application.Requests.Notifications;
using Moav.Contracts.Requests;
using Moav.Contracts.Serialization;
using Moav.Contracts.Subscriptions;

namespace Moav.Client.Tests;

public sealed class RequestTests
{
    private static readonly JsonElement Wire = JsonSerializer.Deserialize<JsonElement>(
        File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Fixtures", "wire.json")));

    private static SubmitRequest Submission => Wire.GetProperty("submit").Deserialize<SubmitRequest>(MoavJson.Options)!;

    [Fact]
    public async Task ServeTypeScriptReplayTest()
    {
        var directory = Environment.GetEnvironmentVariable("MOAV_REPLAY_DIRECTORY");
        Assert.SkipWhen(string.IsNullOrEmpty(directory), "Started by the TypeScript replay test.");
        var token = TestContext.Current.CancellationToken;
        await using var gateway = new KestrelGateway { Operations = true, InvocationLog = Path.Combine(directory!, "invocations") };
        await gateway.InitializeAsync();
        await File.WriteAllTextAsync(Path.Combine(directory!, "address"), gateway.BaseAddress.AbsoluteUri, token);
        await Eventually.TrueAsync(() => File.Exists(Path.Combine(directory!, "stop")), "TypeScript test completed", TimeSpan.FromMinutes(2));
    }

    [Fact]
    public async Task LostAcknowledgementReplaysCommittedWorkBeforeConnect()
    {
        var token = TestContext.Current.CancellationToken;
        await using var gateway = new KestrelGateway { Operations = true };
        await gateway.InitializeAsync();
        using var handler = new DropAcknowledgement();
        using var http = new HttpClient(handler);
        await using ICommunicationClient client = new CommunicationClient(gateway.Options(), http);
        var request = Submission;
        var operations = await client.GetOperationsAsync(search: request.OperationId, cancellationToken: token);
        Assert.Equal(request.OperationId, Assert.Single(operations.Items).Id);
        Assert.Equal(request.OperationId, (await client.GetOperationAsync(request.OperationId, request.ProviderId, token)).Id);
        await using var handle = await client.SubmitAsync(request, token);
        Assert.True(handle.Acceptance.Replayed);
        Assert.Equal(handler.Committed, handle.RequestId);
        Assert.Equal(2, handler.Bodies.Count);
        Assert.Equal(handler.Bodies[0], handler.Bodies[1]);
        var result = await handle.WaitAsync(token).WaitAsync(KestrelGateway.HangGuard, token);
        Assert.Equal(RequestStatus.Succeeded, result.Status);
        var page = await client.GetRequestsAsync(new(CorrelationId: request.CorrelationId, Status: result.Status), cancellationToken: token);
        Assert.Equal(handle.RequestId, Assert.Single(page.Items).RequestId);
        var events = await client.GetRequestEventsAsync(handle.RequestId, cancellationToken: token);
        Assert.Single(events.Items, item => item.Status == RequestStatus.Running);
        Assert.Equal(handle.RequestId, Assert.Single(gateway.Invocations));
        var error = await Assert.ThrowsAsync<MoavApiException>(() => client.SubmitAsync(request with { TimeoutMs = 30000 }, token));
        Assert.Equal("IDEMPOTENCY_KEY_CONFLICT", error.Code);
    }

    private sealed class DropAcknowledgement() : DelegatingHandler(new SocketsHttpHandler())
    {
        public List<string> Bodies { get; } = [];
        public string? Committed { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var response = await base.SendAsync(request, cancellationToken);
            if (response.StatusCode == HttpStatusCode.Accepted)
            {
                Bodies.Add(await request.Content!.ReadAsStringAsync(cancellationToken));
                if (Bodies.Count == 1)
                {
                    using (response)
                    {
                        Committed = JsonSerializer.Deserialize<RequestAccepted>(await response.Content.ReadAsStringAsync(cancellationToken), MoavJson.Options)!.RequestId;
                        throw new HttpRequestException("Acknowledgement lost after commit.");
                    }
                }
            }
            return response;
        }
    }

    [Fact]
    public async Task StoppingLocalWaitDoesNotCancelAndExplicitConflictIsStructured()
    {
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        using var handler = new FakeHandler((message, i) =>
        {
            if (i == 1)
            {
                return FakeHandler.Json(HttpStatusCode.Accepted, Wire.GetProperty("accepted").GetProperty("body").GetRawText());
            }
            if (message.Method == HttpMethod.Get)
            {
                stop.Cancel();
                return FakeHandler.Json(HttpStatusCode.OK, Wire.GetProperty("details").GetProperty("accepted").GetRawText());
            }
            var conflict = Wire.GetProperty("errors").EnumerateArray().Single(e => e.GetProperty("code").GetString() == "REQUEST_NOT_CANCELLABLE");
            return FakeHandler.Json(HttpStatusCode.Conflict, conflict.GetRawText(), "application/problem+json");
        });
        using var http = new HttpClient(handler);
        await using var client = new CommunicationClient(new() { BaseAddress = new Uri("http://localhost") }, http);
        await using var handle = await client.SubmitAsync(Submission, stop.Token);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => handle.WaitAsync(stop.Token));
        Assert.Equal(2, handler.Count);
        var error = await Assert.ThrowsAsync<MoavApiException>(() => handle.CancelAsync(TestContext.Current.CancellationToken));
        Assert.Equal("REQUEST_NOT_CANCELLABLE", error.Code);
        Assert.Equal("/api/v1/requests/req-0001/cancel", handler.Requests.Last().Uri.AbsolutePath);
        Assert.Null(handler.Requests.Last().Body);
    }

    [Fact]
    public async Task DisposalReturnsAtTimeoutAndRetriesUntilConfirmed()
    {
        var token = TestContext.Current.CancellationToken;
        var faults = new HubSeams();
        faults.FailNextUnsubscribe(100);
        var clock = new FakeTimeProvider();
        var timeout = TimeSpan.FromSeconds(2);
        await using var gateway = new KestrelGateway(faults);
        await gateway.InitializeAsync();
        await using var client = gateway.CreateSdkClient(o =>
        {
            o.TimeProvider = clock;
            o.RequestTimeout = timeout;
        });
        await client.ConnectAsync(token);
        var watch = await client.WatchRequestsAsync(all: true, cancellationToken: token);
        var disposal = watch.DisposeAsync().AsTask();
        await Eventually.TrueAsync(() => faults.UnsubscribeInvocations > 0, "release attempted");
        clock.Advance(timeout);
        await disposal.WaitAsync(TimeSpan.FromSeconds(2), token);
        Assert.Equal(1, client.ActiveSubscriptionCount);
        faults.FailNextUnsubscribe(0);
        await Eventually.TrueAsync(() =>
        {
            clock.Advance(timeout);
            return client.ActiveSubscriptionCount == 0;
        }, "release confirmed");
        Assert.Equal(0, gateway.Services.GetRequiredService<RequestNotificationBroker>().Count);
    }

    [Fact]
    public async Task FiltersShareConnectionRecoverAndReleaseIndependently()
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        var token = deadline.Token;
        await using var gateway = new KestrelGateway { Operations = true };
        await gateway.InitializeAsync();
        deadline.CancelAfter(TimeSpan.FromSeconds(25));
        var broker = gateway.Services.GetRequiredService<RequestNotificationBroker>();
        await using ICommunicationClient client = gateway.CreateSdkClient();
        await client.ConnectAsync(token);
        await using var all = await client.WatchRequestsAsync(all: true, cancellationToken: token);
        await using var correlated = await client.WatchRequestsAsync(correlationIds: [Submission.CorrelationId!], cancellationToken: token);
        var steps = Submission with
        {
            OperationId = "a.run-steps",
            EntityId = null,
            Input = JsonSerializer.SerializeToElement(new { steps = 4, stepMs = 8000 }),
        };
        await using var handle = await client.SubmitAsync(steps, token);
        await using var byId = await client.WatchRequestsAsync(requestIds: [handle.RequestId], cancellationToken: token);
        Assert.Equal(3, broker.Count);
        Assert.Equal(1, gateway.OpenHubConnections);
        Assert.Equal(handle.RequestId, (await all.Updates.ReadAsync(token)).Change?.RequestId);
        Assert.Equal(handle.RequestId, (await correlated.Updates.ReadAsync(token)).Change?.RequestId);
        using var local = CancellationTokenSource.CreateLinkedTokenSource(token);
        var wait = handle.WaitAsync(local.Token);
        await Eventually.TrueAsync(() => handle.Status == RequestStatus.Running && broker.Count == 4, "connected wait");
        await local.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => wait);
        Assert.Equal(3, broker.Count);
        Assert.Equal(RequestStatus.Running, (await client.GetRequestAsync(handle.RequestId, token)).Status);

        var other = Submission with { IdempotencyKey = "another-key", CorrelationId = "another-correlation" };
        await using var unrelated = await client.SubmitAsync(other, token);
        while ((await all.Updates.ReadAsync(token)).Change?.RequestId != unrelated.RequestId)
        {
            token.ThrowIfCancellationRequested();
        }
        await all.DisposeAsync();
        await all.DisposeAsync();
        Assert.Equal(2, broker.Count);
        gateway.AbortHubConnections();
        await Eventually.TrueAsync(() => gateway.HubConnectionsAccepted > 1 && broker.Count == 2, "request watches restored");
        var cancelled = await handle.CancelAsync(token);
        Assert.True(cancelled.Status is RequestStatus.Cancelled or RequestStatus.CancellationRequested);
        using var guard = CancellationTokenSource.CreateLinkedTokenSource(token);
        guard.CancelAfter(KestrelGateway.HangGuard);
        foreach (var watch in new[] { byId, correlated })
        {
            var recovered = false;
            while (true)
            {
                var update = await watch.Updates.ReadAsync(guard.Token);
                if (update.Change != null)
                {
                    Assert.Equal(handle.RequestId, update.Change.RequestId);
                }
                recovered |= update.RequiresRefresh;
                if (update.Change?.Status == RequestStatus.Cancelled)
                {
                    Assert.True(recovered);
                    Assert.Equal(handle.RequestId, update.Change.RequestId);
                    break;
                }
            }
        }
        await client.DisconnectAsync(token);
        await Eventually.TrueAsync(() => broker.Count == 0, "request cleanup");
        await byId.Updates.Completion.WaitAsync(KestrelGateway.HangGuard, token);
        await correlated.Updates.Completion.WaitAsync(KestrelGateway.HangGuard, token);
    }

    [Fact]
    public async Task RevisionGapsWakeWaitAndReconnectRetrievesMissedTerminalExactlyOnce()
    {
        var token = TestContext.Current.CancellationToken;
        var faults = new HubSeams();
        await using var gateway = new KestrelGateway(faults);
        await gateway.InitializeAsync();
        using var handler = new ScriptedRequests();
        using var http = new HttpClient(handler);
        await using var client = new CommunicationClient(gateway.Options(o => o.TimeProvider = new FakeTimeProvider()), http);
        await client.ConnectAsync(token);
        await using var handle = await client.SubmitAsync(Submission, token);
        var wait = handle.WaitAsync(token);
        await Eventually.TrueAsync(() => faults.RequestAck != null && handle.Current != null, "initial reconciliation");
        var ack = faults.RequestAck!;
        Task Notify(long sequence, long revision) => faults.Caller!.SendAsync(HubNames.RequestChanged,
            new RequestChanged(ack.GatewaySessionId, ack.Generation, ack.SubscriptionId, sequence, handle.RequestId,
                Submission.OperationId, revision, DateTimeOffset.UnixEpoch, RequestStatus.Running, false), token);
        await Notify(1, 4);
        await Eventually.TrueAsync(() => handle.Revision == 4, "revision gap reconciled");
        await Notify(2, 4);
        await Notify(3, 2);
        await Notify(5, 5);
        await Eventually.TrueAsync(() => handler.Reads >= 3, "authoritative reread");
        Assert.Equal(4, handle.Revision);
        handler.Completed = true;
        gateway.AbortHubConnections();
        var result = await wait.WaitAsync(KestrelGateway.HangGuard, token);
        Assert.Equal(RequestStatus.Succeeded, result.Status);
        Assert.Equal(6, handle.Revision);
        Assert.Same(result, await handle.WaitAsync(token));
        Assert.Equal(1, handler.TerminalReads);
        await Eventually.TrueAsync(() => gateway.Services.GetRequiredService<RequestNotificationBroker>().Count == 0, "wait unsubscribed");
    }

    private sealed class ScriptedRequests() : DelegatingHandler(new SocketsHttpHandler())
    {
        public volatile bool Completed;
        public int Reads;
        public int TerminalReads;

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (!request.RequestUri!.AbsolutePath.StartsWith("/api/v1/requests", StringComparison.Ordinal))
            {
                return base.SendAsync(request, cancellationToken);
            }
            if (request.Method == HttpMethod.Post)
            {
                return Task.FromResult(FakeHandler.Json(HttpStatusCode.Accepted, Wire.GetProperty("accepted").GetProperty("body").GetRawText()));
            }
            var read = Interlocked.Increment(ref Reads);
            var terminal = Completed;
            if (terminal)
            {
                Interlocked.Increment(ref TerminalReads);
            }
            var detail = Wire.GetProperty("details").GetProperty(terminal ? "succeeded" : "accepted").Deserialize<RequestDetail>(MoavJson.Options)!;
            detail = terminal ? detail with { Revision = 6 } : read == 2 ? detail with { Status = RequestStatus.Running, Revision = 4 } : detail;
            return Task.FromResult(FakeHandler.Json(HttpStatusCode.OK, JsonSerializer.Serialize(detail, MoavJson.Options)));
        }
    }

    [Fact]
    public async Task TerminalNotificationCanPrecedeSubmissionResponse()
    {
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        var token = stop.Token;
        await using var gateway = new KestrelGateway { Operations = true };
        await gateway.InitializeAsync();
        using var handler = new HoldAcknowledgement();
        using var http = new HttpClient(handler);
        await using var client = new CommunicationClient(gateway.Options(), http);
        await client.ConnectAsync(token);
        stop.CancelAfter(KestrelGateway.HangGuard);
        await using var watch = await client.WatchRequestsAsync(all: true, cancellationToken: token);
        var pending = client.SubmitAsync(Submission, token);
        RequestChanged? terminal;
        do
        {
            terminal = (await watch.Updates.ReadAsync(token)).Change;
        }
        while (terminal?.Status != RequestStatus.Succeeded);
        Assert.False(pending.IsCompleted);
        handler.Release.SetResult();
        await using var handle = await pending;
        Assert.Equal(terminal.RequestId, handle.RequestId);
        var waits = await Task.WhenAll(handle.WaitAsync(token), handle.WaitAsync(token));
        Assert.Same(waits[0], waits[1]);
        Assert.Equal(terminal.Revision, handle.Revision);
        Assert.NotNull(waits[0].Outcome?.Result);
        Assert.Equal(1, handler.Reads);
        Assert.Equal(1, client.ActiveSubscriptionCount);
    }

    private sealed class HoldAcknowledgement() : DelegatingHandler(new SocketsHttpHandler())
    {
        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public int Reads;

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var response = await base.SendAsync(request, cancellationToken);
            if (response.StatusCode == HttpStatusCode.Accepted)
            {
                await Release.Task.WaitAsync(cancellationToken);
            }
            else if (request.RequestUri!.AbsolutePath.StartsWith("/api/v1/requests/", StringComparison.Ordinal))
            {
                Interlocked.Increment(ref Reads);
            }
            return response;
        }
    }

    [Fact]
    public async Task RejectsMalformedTerminalOutcomes()
    {
        var cases = JsonElement.Parse(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Fixtures", "malformed-outcomes.json")));
        foreach (var item in cases.EnumerateArray())
        {
            var body = System.Text.Json.Nodes.JsonNode.Parse(Wire.GetProperty("details").GetProperty("accepted").GetRawText())!;
            foreach (var field in item.EnumerateObject())
            {
                body[field.Name] = System.Text.Json.Nodes.JsonNode.Parse(field.Value.GetRawText());
            }
            using var handler = new FakeHandler((_, _) => FakeHandler.Json(HttpStatusCode.OK, body.ToJsonString()));
            using var http = new HttpClient(handler);
            await using var client = new CommunicationClient(new() { BaseAddress = new Uri("http://localhost") }, http);
            await Assert.ThrowsAsync<MoavConnectionException>(() => client.GetRequestAsync("req-0001", TestContext.Current.CancellationToken));
        }
    }

    [Theory]
    [InlineData("succeeded", RequestStatus.Succeeded)]
    [InlineData("succeededNullResult", RequestStatus.Succeeded)]
    [InlineData("invalidOutput", RequestStatus.Failed)]
    [InlineData("cancelled", RequestStatus.Cancelled)]
    [InlineData("timedOut", RequestStatus.TimedOut)]
    [InlineData("indeterminate", RequestStatus.Indeterminate)]
    public async Task ExecuteReadsTerminalDetailOnce(string name, RequestStatus status)
    {
        var detail = Wire.GetProperty("details").GetProperty(name);
        var id = detail.GetProperty("requestId").GetString();
        using var handler = new FakeHandler((_, i) => i == 1
            ? FakeHandler.Json(HttpStatusCode.Accepted, $$"""{"requestId":"{{id}}","status":"accepted","revision":"1","replayed":false}""")
            : FakeHandler.Json(HttpStatusCode.OK, detail.GetRawText()));
        using var http = new HttpClient(handler);
        await using ICommunicationClient client = new CommunicationClient(new() { BaseAddress = new Uri("http://localhost") }, http);
        var result = await client.ExecuteAsync(Submission, TestContext.Current.CancellationToken);
        Assert.Equal(status, result.Status);
        Assert.NotNull(result.Outcome);
        if (name == "succeededNullResult")
        {
            Assert.Equal(JsonValueKind.Null, result.Outcome.Result?.ValueKind);
        }
        if (name == "invalidOutput")
        {
            Assert.True(result.Outcome.EffectUncertain);
            Assert.Equal("PROVIDER_OUTPUT_INVALID", result.Outcome.Error?.Code);
        }
        Assert.Equal(2, handler.Count);
        Assert.Equal("/api/v1/requests/" + id, handler.Requests.Last().Uri.AbsolutePath);
    }
}
