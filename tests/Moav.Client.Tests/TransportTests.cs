using System.Net;
using System.Net.Http.Headers;
using Microsoft.AspNetCore.SignalR.Client;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;
using Moav.Client.Internal;
using Moav.Contracts.Errors;
using Moav.Contracts.Identity;

namespace Moav.Client.Tests;

/// <summary>REST behaviour against scripted responses: retries, compatibility, problem mapping, cancellation, ownership.</summary>
public sealed class TransportTests
{
    private static readonly Uri Base = new("http://gateway.test/");
    private static readonly StreamKey Level = new("demo.uav-a", "unit-a", "a.level");

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static (CommunicationClient Client, FakeHandler Handler, HttpClient Http) Create(
        Func<HttpRequestMessage, int, HttpResponseMessage> respond,
        Action<CommunicationClientOptions>? configure = null)
    {
        var handler = new FakeHandler(respond);
        var http = new HttpClient(handler);
        var options = new CommunicationClientOptions { BaseAddress = Base, RetryBaseDelay = TimeSpan.FromMilliseconds(1) };
        configure?.Invoke(options);
        return (new CommunicationClient(options, http), handler, http);
    }

    [Theory]
    [InlineData("missing")]
    [InlineData("duplicate")]
    [InlineData("null")]
    [InlineData("provider")]
    [InlineData("entity")]
    [InlineData("latest")]
    [InlineData("lastValid")]
    [InlineData("session")]
    public async Task Current_state_requires_the_requested_streams_and_consistent_observations(string fault)
    {
        var provider = fault == "provider" ? "other" : "p";
        var entity = fault == "entity" ? "other" : "a";
        var session = fault == "session" ? "other" : "gw";
        var nested = fault is "latest" or "lastValid" ? "other" : "a";
        var field = fault == "lastValid" ? "lastValid" : "latest";
        var observation = $$"""{"gatewaySessionId":"{{session}}","providerId":"p","entityId":"{{nested}}","signalId":"x","availability":"present","value":1,"ingestionSequence":"1"}""";
        var state = $$"""{"providerId":"{{provider}}","entityId":"{{entity}}","signalId":"x","{{field}}":{{observation}}}""";
        var items = fault switch
        {
            "missing" => "",
            "null" => "null",
            "duplicate" => state + "," + state,
            _ => state,
        };
        var body = $$"""{"gatewaySessionId":"gw","catalogRevision":"r","items":[{{items}}]}""";
        var (client, _, http) = Create((_, _) => FakeHandler.Json(HttpStatusCode.OK, body));
        await using var sdk = client;
        using var transport = http;

        await Assert.ThrowsAsync<MoavConnectionException>(() => sdk.QueryCurrentSignalsAsync([new StreamKey("p", "a", "x")], Ct));
    }

    [Fact]
    public async Task Mutating_content_type_in_one_client_does_not_affect_another()
    {
        const string response = """{"gatewaySessionId":"gw-000000000001","catalogRevision":"r","items":[{"providerId":"demo.uav-a","entityId":"unit-a","signalId":"a.level"}]}""";
        var first = Create((request, _) =>
        {
            request.Content!.Headers.ContentType!.MediaType = "text/plain";
            return FakeHandler.Json(HttpStatusCode.OK, response);
        });
        using var firstHttp = first.Http;
        await using var clientA = first.Client;
        await clientA.QueryCurrentSignalsAsync([Level], Ct);

        string? mediaType = null;
        var second = Create((request, _) =>
        {
            mediaType = request.Content!.Headers.ContentType!.MediaType;
            return FakeHandler.Json(HttpStatusCode.OK, response);
        });
        using var secondHttp = second.Http;
        await using var clientB = second.Client;
        await clientB.QueryCurrentSignalsAsync([Level], Ct);

        Assert.Equal("application/json", mediaType);
    }

    [Fact]
    public async Task An_incompatible_api_major_fails_connect_before_any_hub_traffic()
    {
        var (client, handler, http) = Create((_, _) => FakeHandler.Json(HttpStatusCode.OK, FakeHandler.SystemInfo("2.0")));
        await using var _ = client;
        using var __ = http;

        var error = await Assert.ThrowsAsync<MoavCompatibilityException>(() => client.ConnectAsync(Ct));

        Assert.Equal("2.0", error.ServerApiVersion);
        Assert.Equal("1.0", error.ClientApiVersion);
        var request = Assert.Single(handler.Requests);
        Assert.Equal("/api/v1/system/info", request.Uri.AbsolutePath);
        Assert.Equal(ConnectionStatus.Incompatible, client.Status);
        await Assert.ThrowsAsync<MoavCompatibilityException>(() => client.SubscribeSignalsAsync([Level], null, Ct));
    }

    [Fact]
    public async Task A_gateway_without_a_provider_fails_connect_with_its_404()
    {
        // With no provider configured the gateway maps only /health/*: /api/v1 answers 404.
        var (client, handler, http) = Create((_, _) => new HttpResponseMessage(HttpStatusCode.NotFound));
        await using var _ = client;
        using var __ = http;

        var error = await Assert.ThrowsAsync<MoavApiException>(() => client.ConnectAsync(Ct));

        Assert.Equal(HttpStatusCode.NotFound, error.Status);
        Assert.Equal(1, handler.Count);
        Assert.Equal(ConnectionStatus.Disconnected, client.Status);
    }

    [Fact]
    public async Task A_transient_503_is_retried_and_then_succeeds()
    {
        var (client, handler, http) = Create((_, attempt) => attempt == 1
            ? FakeHandler.Problem(HttpStatusCode.ServiceUnavailable, ErrorCodes.ProviderUnavailable)
            : FakeHandler.Json(HttpStatusCode.OK, FakeHandler.SystemInfo("1.0")));
        await using var _ = client;
        using var __ = http;

        var info = await client.GetSystemInfoAsync(Ct);

        Assert.Equal("1.0", info.ApiVersion);
        Assert.Equal(2, handler.Count);
    }

    [Theory]
    [InlineData(HttpStatusCode.BadRequest)]
    [InlineData(HttpStatusCode.NotFound)]
    [InlineData(HttpStatusCode.InternalServerError)]
    [InlineData(HttpStatusCode.NotImplemented)]
    public async Task Non_transient_errors_are_not_retried(HttpStatusCode status)
    {
        var (client, handler, http) = Create((_, _) => FakeHandler.Problem(status, ErrorCodes.ValidationFailed));
        await using var _ = client;
        using var __ = http;

        var error = await Assert.ThrowsAsync<MoavApiException>(() => client.GetSignalsAsync(cancellationToken: Ct));

        Assert.Equal(status, error.Status);
        Assert.Equal(1, handler.Count);
    }

    [Theory]
    [InlineData(HttpStatusCode.RequestTimeout)]
    [InlineData(HttpStatusCode.TooManyRequests)]
    [InlineData(HttpStatusCode.BadGateway)]
    [InlineData(HttpStatusCode.ServiceUnavailable)]
    [InlineData(HttpStatusCode.GatewayTimeout)]
    public async Task Transient_errors_stop_after_three_attempts(HttpStatusCode status)
    {
        var (client, handler, http) = Create((_, _) => FakeHandler.Problem(status, ErrorCodes.InternalError));
        await using var _ = client;
        using var __ = http;

        var error = await Assert.ThrowsAsync<MoavApiException>(() => client.GetSystemInfoAsync(Ct));

        Assert.Equal(status, error.Status);
        Assert.Equal(3, handler.Count);
    }

    [Fact]
    public async Task Transport_failures_are_retried_and_wrapped()
    {
        var (client, handler, http) = Create((_, _) => throw new HttpRequestException("connection refused"));
        await using var _ = client;
        using var __ = http;

        var error = await Assert.ThrowsAsync<MoavConnectionException>(() => client.GetCatalogAsync(cancellationToken: Ct));

        Assert.IsType<HttpRequestException>(error.InnerException);
        Assert.Equal(3, handler.Count);
    }

    [Fact]
    public async Task The_idempotent_current_query_is_retried()
    {
        var (client, handler, http) = Create((_, attempt) => attempt < 3
            ? new HttpResponseMessage(HttpStatusCode.BadGateway)
            : FakeHandler.Json(HttpStatusCode.OK, """{"gatewaySessionId":"gw-000000000001","catalogRevision":"r","items":[{"providerId":"demo.uav-a","entityId":"unit-a","signalId":"a.level"}]}"""));
        await using var _ = client;
        using var __ = http;

        var result = await client.QueryCurrentSignalsAsync([Level], Ct);

        Assert.Single(result.Items);
        Assert.Equal(3, handler.Count);
        Assert.All(handler.Requests, r => Assert.Contains("\"signalId\":\"a.level\"", r.Body, StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_retry_after_beyond_the_request_budget_fails_without_waiting()
    {
        var (client, handler, http) = Create(
            (_, _) =>
            {
                var response = FakeHandler.Problem(HttpStatusCode.TooManyRequests, ErrorCodes.LimitExceeded);
                response.Headers.RetryAfter = new RetryConditionHeaderValue(TimeSpan.FromMinutes(5));
                return response;
            },
            options => options.RequestTimeout = TimeSpan.FromSeconds(5));
        await using var _ = client;
        using var __ = http;

        var error = await Assert.ThrowsAsync<MoavApiException>(() => client.GetSystemInfoAsync(Ct).WaitAsync(KestrelGateway.HangGuard, Ct));

        Assert.Equal(HttpStatusCode.TooManyRequests, error.Status);
        Assert.Equal(1, handler.Count);
    }

    [Fact]
    public async Task A_short_retry_after_is_honoured_before_the_next_attempt()
    {
        var clock = new FakeTimeProvider();
        var (client, handler, http) = Create(
            (_, attempt) =>
            {
                if (attempt > 1)
                {
                    return FakeHandler.Json(HttpStatusCode.OK, FakeHandler.SystemInfo("1.0"));
                }

                var response = new HttpResponseMessage(HttpStatusCode.ServiceUnavailable);
                response.Headers.RetryAfter = new RetryConditionHeaderValue(TimeSpan.FromSeconds(10));
                return response;
            },
            options => options.TimeProvider = clock);
        await using var _ = client;
        using var __ = http;

        var call = client.GetSystemInfoAsync(Ct);
        await Eventually.TrueAsync(() => handler.Count == 1, "the first attempt");

        // The jittered backoff is milliseconds; Retry-After (10 s of manual time) wins.
        clock.Advance(TimeSpan.FromSeconds(9.9));
        Assert.False(call.IsCompleted);
        Assert.Equal(1, handler.Count);
        clock.Advance(TimeSpan.FromSeconds(0.1));

        Assert.Equal("1.0", (await call.WaitAsync(KestrelGateway.HangGuard, Ct)).ApiVersion);
        Assert.Equal(2, handler.Count);
    }

    [Fact]
    public async Task Abandoned_connection_failure_is_observed_after_all_waiters_cancel()
    {
        const string version = "9876.54";
        var leaked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        void OnUnobserved(object? sender, UnobservedTaskExceptionEventArgs args)
        {
            if (args.Exception.InnerException is MoavCompatibilityException { ServerApiVersion: version })
            {
                args.SetObserved();
                leaked.TrySetResult();
            }
        }

        static async Task<WeakReference> AbandonAsync()
        {
            var clock = new FakeTimeProvider();
            var (client, handler, http) = Create((_, attempt) => attempt <= 2
                ? throw new HttpRequestException("offline")
                : FakeHandler.Json(HttpStatusCode.OK, FakeHandler.SystemInfo(version)), o => o.TimeProvider = clock);
            await using var sdk = client;
            using var transport = http;
            using var cancel = CancellationTokenSource.CreateLinkedTokenSource(Ct);
            var waiter = sdk.ConnectAsync(cancel.Token);
            await Eventually.TrueAsync(() => handler.Count == 2, "shared attempt in backoff");
            await cancel.CancelAsync();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => waiter);

            await Eventually.TrueAsync(() =>
            {
                clock.Advance(TimeSpan.FromSeconds(2));
                return sdk.Status == ConnectionStatus.Incompatible;
            }, "abandoned attempt failed");
            return new WeakReference(sdk);
        }

        TaskScheduler.UnobservedTaskException += OnUnobserved;
        try
        {
            var abandoned = await Task.Run(AbandonAsync, Ct);
            await Eventually.TrueAsync(() =>
            {
                GC.Collect();
                GC.WaitForPendingFinalizers();
                return !abandoned.IsAlive;
            }, "abandoned client collected");
            Assert.False(leaked.Task.IsCompleted);
        }
        finally
        {
            TaskScheduler.UnobservedTaskException -= OnUnobserved;
        }
    }

    [Fact]
    public async Task Initial_connection_failures_are_retried_on_the_schedule_and_incompatibility_stops_them()
    {
        var clock = new FakeTimeProvider();
        var (client, handler, http) = Create(
            (_, attempt) => attempt <= 2 ? throw new HttpRequestException("refused") : FakeHandler.Json(HttpStatusCode.OK, FakeHandler.SystemInfo("2.0")),
            options => options.TimeProvider = clock);
        await using var _ = client;
        using var __ = http;

        var connect = client.ConnectAsync(Ct);

        // One retry owner: the REST layer makes single attempts (MaxRetryAttempts 3 does not multiply them). Attempt 1 fails,
        // attempt 2 follows immediately, attempt 3 after about one second.
        await Eventually.TrueAsync(() => handler.Count == 2, "the immediate second attempt");
        await Task.Delay(TimeSpan.FromMilliseconds(100), Ct);
        Assert.Equal(2, handler.Count);
        clock.Advance(TimeSpan.FromSeconds(0.85));
        Assert.Equal(2, handler.Count);
        await AdvanceUntilAsync(clock, connect);
        await Assert.ThrowsAsync<MoavCompatibilityException>(() => connect);
        Assert.Equal(3, handler.Count);
        Assert.Equal(ConnectionStatus.Incompatible, client.Status);
    }

    [Fact]
    public async Task Initial_connection_retries_end_at_the_connect_deadline()
    {
        var clock = new FakeTimeProvider();
        var (client, handler, http) = Create(
            (_, _) => throw new HttpRequestException("refused"),
            options =>
            {
                options.TimeProvider = clock;
                options.ConnectTimeout = TimeSpan.FromSeconds(4);
            });
        await using var _ = client;
        using var __ = http;

        var connect = client.ConnectAsync(Ct);
        await AdvanceUntilAsync(clock, connect);

        var error = await Assert.ThrowsAsync<MoavConnectionException>(() => connect);
        Assert.Contains("attempts within", error.Message, StringComparison.Ordinal);
        Assert.IsType<MoavConnectionException>(error.InnerException);
        Assert.InRange(handler.Count, 3, 4);
        Assert.Equal(ConnectionStatus.Disconnected, client.Status);
    }

    [Fact]
    public async Task Connect_honours_a_retry_after_longer_than_the_request_budget_within_the_connect_deadline()
    {
        var clock = new FakeTimeProvider();
        var (client, handler, http) = Create(
            (_, attempt) =>
            {
                if (attempt > 1)
                {
                    return FakeHandler.Json(HttpStatusCode.OK, FakeHandler.SystemInfo("2.0"));
                }

                var response = FakeHandler.Problem(HttpStatusCode.ServiceUnavailable, ErrorCodes.ProviderUnavailable);
                response.Headers.RetryAfter = new RetryConditionHeaderValue(TimeSpan.FromSeconds(20));
                return response;
            },
            options =>
            {
                options.TimeProvider = clock;
                options.RequestTimeout = TimeSpan.FromSeconds(5);
                options.ConnectTimeout = TimeSpan.FromSeconds(60);
            });
        await using var _ = client;
        using var __ = http;

        var connect = client.ConnectAsync(Ct);
        await Eventually.TrueAsync(() => handler.Count == 1, "the first attempt");

        // The schedule says about one second; the gateway asked for 20 s, beyond the 5 s request budget.
        await AdvanceAsync(clock, TimeSpan.FromSeconds(19.9));
        Assert.Equal(1, handler.Count);
        Assert.False(connect.IsCompleted);
        await AdvanceUntilAsync(clock, connect);

        await Assert.ThrowsAsync<MoavCompatibilityException>(() => connect);
        Assert.Equal(2, handler.Count);
    }

    [Fact]
    public async Task Connect_fails_at_once_when_retry_after_exceeds_the_connect_deadline()
    {
        var clock = new FakeTimeProvider();
        var (client, handler, http) = Create(
            (_, _) =>
            {
                var response = FakeHandler.Problem(HttpStatusCode.TooManyRequests, ErrorCodes.InternalError);
                response.Headers.RetryAfter = new RetryConditionHeaderValue(TimeSpan.FromSeconds(120));
                return response;
            },
            options =>
            {
                options.TimeProvider = clock;
                options.ConnectTimeout = TimeSpan.FromSeconds(60);
            });
        await using var _ = client;
        using var __ = http;

        var error = await Assert.ThrowsAsync<MoavConnectionException>(() => client.ConnectAsync(Ct).WaitAsync(KestrelGateway.HangGuard, Ct));

        Assert.Equal(HttpStatusCode.TooManyRequests, Assert.IsType<MoavApiException>(error.InnerException).Status);
        Assert.Equal(1, handler.Count);
    }

    [Theory]
    [InlineData(HttpStatusCode.BadRequest)]
    [InlineData(HttpStatusCode.InternalServerError)]
    [InlineData(HttpStatusCode.NotImplemented)]
    [InlineData(HttpStatusCode.HttpVersionNotSupported)]
    public async Task Connect_does_not_retry_permanent_statuses(HttpStatusCode status)
    {
        var clock = new FakeTimeProvider();
        var (client, handler, http) = Create((_, _) => FakeHandler.Problem(status, ErrorCodes.InternalError), options => options.TimeProvider = clock);
        await using var _ = client;
        using var __ = http;

        var error = await Assert.ThrowsAsync<MoavApiException>(() => client.ConnectAsync(Ct).WaitAsync(KestrelGateway.HangGuard, Ct));

        Assert.Equal(status, error.Status);
        Assert.Equal(1, handler.Count);
        Assert.Equal(ConnectionStatus.Disconnected, client.Status);
    }

    [Fact]
    public async Task A_response_body_that_fails_after_the_headers_is_retried_as_a_transport_failure()
    {
        var (client, handler, http) = Create((_, attempt) => attempt == 1
            ? FailingBody()
            : FakeHandler.Json(HttpStatusCode.OK, FakeHandler.SystemInfo("1.0")));
        await using var _ = client;
        using var __ = http;

        var info = await client.GetSystemInfoAsync(Ct);

        Assert.Equal("1.0", info.ApiVersion);
        Assert.Equal(2, handler.Count);
    }

    [Fact]
    public async Task A_response_body_that_keeps_failing_surfaces_as_a_connection_exception_after_the_retry_budget()
    {
        var (client, handler, http) = Create((_, _) => FailingBody());
        await using var _ = client;
        using var __ = http;

        var error = await Assert.ThrowsAsync<MoavConnectionException>(() => client.GetSignalsAsync(cancellationToken: Ct));

        Assert.IsType<IOException>(error.InnerException);
        Assert.Equal(3, handler.Count);
    }

    [Fact]
    public async Task Cancellation_while_reading_a_response_body_stays_cancellation()
    {
        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        var (client, handler, http) = Create((_, _) => FailingBody(() => cancel.Cancel()));
        await using var _ = client;
        using var __ = http;

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => client.GetSystemInfoAsync(cancel.Token));
        Assert.Equal(1, handler.Count);
    }

    [Fact]
    public async Task Concurrent_disposals_share_one_teardown_and_block_reuse()
    {
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var http = new HttpClient(new StuckHandler(started, release.Task));
        var client = new CommunicationClient(new CommunicationClientOptions { BaseAddress = Base }, http);
        var connect = client.ConnectAsync(Ct);
        await started.Task.WaitAsync(KestrelGateway.HangGuard, Ct);

        // The connection attempt ignores cancellation, so teardown cannot finish until it is released.
        var first = Task.Run(async () => await client.DisposeAsync(), Ct);
        var second = Task.Run(async () => await client.DisposeAsync(), Ct);
        await Task.Delay(TimeSpan.FromMilliseconds(200), Ct);
        Assert.False(first.IsCompleted);
        Assert.False(second.IsCompleted);
        Assert.Equal(ConnectionStatus.Disposed, client.Status);
        await Assert.ThrowsAsync<ObjectDisposedException>(() => client.ConnectAsync(Ct));

        release.SetResult();
        await Task.WhenAll(first, second).WaitAsync(KestrelGateway.HangGuard, Ct);
        await client.DisposeAsync();
        await Assert.ThrowsAsync<ObjectDisposedException>(() => connect.WaitAsync(KestrelGateway.HangGuard, Ct));
        await Assert.ThrowsAsync<ObjectDisposedException>(() => client.GetSystemInfoAsync(Ct));
        await Assert.ThrowsAsync<ObjectDisposedException>(() => client.SubscribeSignalsAsync([Level], null, Ct));
        await Assert.ThrowsAsync<ObjectDisposedException>(() => client.DisconnectAsync(Ct));
    }

    [Fact]
    public async Task Disconnect_cancels_a_pending_connect_and_its_wait_is_cancellable()
    {
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var http = new HttpClient(new StuckHandler(started, release.Task));
        await using var client = new CommunicationClient(new CommunicationClientOptions { BaseAddress = Base }, http);

        var connect = client.ConnectAsync(Ct);
        await started.Task.WaitAsync(KestrelGateway.HangGuard, Ct);
        Assert.Equal(ConnectionStatus.Connecting, client.Status);

        // The attempt ignores cancellation while stuck, so the disconnect waits for it; its own token ends the wait.
        using var impatient = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        impatient.CancelAfter(TimeSpan.FromMilliseconds(100));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => client.DisconnectAsync(impatient.Token).WaitAsync(KestrelGateway.HangGuard, Ct));

        release.SetResult();
        var error = await Assert.ThrowsAsync<MoavConnectionException>(() => connect.WaitAsync(KestrelGateway.HangGuard, Ct));
        Assert.Contains("DisconnectAsync", error.Message, StringComparison.Ordinal);
        await client.DisconnectAsync(Ct).WaitAsync(KestrelGateway.HangGuard, Ct);
        Assert.Equal(ConnectionStatus.Disconnected, client.Status);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("repeat")]
    [InlineData("cycle")]
    [InlineData("extra")]
    public async Task Enumeration_rejects_invalid_cursors(string? fault)
    {
        var (client, handler, http) = Create((_, attempt) =>
        {
            var cursor = fault == "cycle" && attempt == 2 ? "second" : fault;
            var page = new { items = Array.Empty<object>(), hasMore = fault != "extra" && attempt < 4, nextCursor = attempt < 4 ? cursor : null };
            return FakeHandler.Json(HttpStatusCode.OK, System.Text.Json.JsonSerializer.Serialize(page));
        });
        await using var sdk = client;
        using var transport = http;

        await Assert.ThrowsAsync<MoavConnectionException>(async () => await sdk.EnumerateEntitiesAsync(cancellationToken: Ct).ToListAsync(Ct));
        Assert.InRange(handler.Count, 1, 3);
    }

    [Fact]
    public async Task Options_enforce_timer_limits()
    {
        var max = TimeSpan.FromMilliseconds(uint.MaxValue - 1);
        await using var finite = new CommunicationClient(new CommunicationClientOptions { BaseAddress = Base, RequestTimeout = max, ConnectTimeout = max });
        await using var infinite = new CommunicationClient(new CommunicationClientOptions { BaseAddress = Base, RequestTimeout = Timeout.InfiniteTimeSpan, ConnectTimeout = Timeout.InfiniteTimeSpan });
        var over = max + TimeSpan.FromMilliseconds(1);
        Assert.Throws<ArgumentException>(() => new CommunicationClient(new CommunicationClientOptions { BaseAddress = Base, RequestTimeout = over }));
        Assert.Throws<ArgumentException>(() => new CommunicationClient(new CommunicationClientOptions { BaseAddress = Base, ConnectTimeout = over }));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Enumeration_checks_cancellation_or_disposal_before_every_item(bool dispose)
    {
        var (client, handler, http) = Create((_, _) => FakeHandler.Json(
            HttpStatusCode.OK,
            """{"items":[{"providerId":"p.x","id":"e1","displayName":"E1"},{"providerId":"p.x","id":"e2","displayName":"E2"},{"providerId":"p.x","id":"e3","displayName":"E3"}],"hasMore":false}"""));
        await using var _ = client;
        using var __ = http;
        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(Ct);

        await using var items = client.EnumerateEntitiesAsync(cancellationToken: cancel.Token).GetAsyncEnumerator(cancel.Token);
        Assert.True(await items.MoveNextAsync());
        Assert.Equal("e1", items.Current.Id);
        if (dispose)
        {
            await client.DisposeAsync();
            await Assert.ThrowsAsync<ObjectDisposedException>(async () => await items.MoveNextAsync());
        }
        else
        {
            await cancel.CancelAsync();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(async () => await items.MoveNextAsync());
        }

        Assert.Equal(1, handler.Count);
    }

    [Fact]
    public async Task Problem_details_map_to_api_exception_fields()
    {
        const string Errors = ""","errors":[{"stream":{"providerId":"demo.uav-a","entityId":"unit-a","signalId":"a.missing"},"code":"UNKNOWN_STREAM","detail":"Unknown signal."}]""";
        var (client, _, http) = Create((_, _) => FakeHandler.Problem(HttpStatusCode.BadRequest, ErrorCodes.UnknownStream, Errors));
        await using var _ = client;
        using var __ = http;

        var error = await Assert.ThrowsAsync<MoavApiException>(() => client.QueryCurrentSignalsAsync([new StreamKey("demo.uav-a", "unit-a", "a.missing")], Ct));

        Assert.Equal(HttpStatusCode.BadRequest, error.Status);
        Assert.Equal(ErrorCodes.UnknownStream, error.Code);
        Assert.Equal("Problem", error.Title);
        Assert.Equal("Something about UNKNOWN_STREAM.", error.Detail);
        Assert.Equal("00-0123456789abcdef0123456789abcdef-0123456789abcdef-01", error.TraceId);
        Assert.NotNull(error.Errors);
        var rejection = Assert.Single(error.Rejections);
        Assert.Equal(new StreamKey("demo.uav-a", "unit-a", "a.missing"), rejection.Stream);
        Assert.Equal(ErrorCodes.UnknownStream, rejection.Code);
    }

    [Fact]
    public async Task A_non_json_error_still_maps_to_api_exception()
    {
        var (client, _, http) = Create((_, _) => new HttpResponseMessage(HttpStatusCode.Forbidden) { Content = new StringContent("nope") });
        await using var _ = client;
        using var __ = http;

        var error = await Assert.ThrowsAsync<MoavApiException>(() => client.GetSystemInfoAsync(Ct));

        Assert.Equal(HttpStatusCode.Forbidden, error.Status);
        Assert.Null(error.Code);
        Assert.Empty(error.Rejections);
    }

    [Fact]
    public async Task The_application_id_header_and_absolute_uris_are_sent_whatever_the_injected_base_address()
    {
        var handler = new FakeHandler((_, _) => FakeHandler.Json(HttpStatusCode.OK, FakeHandler.SystemInfo("1.0")));
        using var http = new HttpClient(handler) { BaseAddress = new Uri("http://elsewhere.test/other/") };
        await using var client = new CommunicationClient(new CommunicationClientOptions { BaseAddress = new Uri("http://gateway.test/prefix"), ApplicationId = "bff-1" }, http);

        await client.GetSystemInfoAsync(Ct);

        var request = Assert.Single(handler.Requests);
        Assert.Equal(new Uri("http://gateway.test/prefix/api/v1/system/info"), request.Uri);
        Assert.Contains("X-Moav-Application-Id: bff-1", request.Headers, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Query_parameters_are_escaped()
    {
        var (client, handler, http) = Create((_, _) => FakeHandler.Json(HttpStatusCode.OK, """{"items":[],"hasMore":false}"""));
        await using var _ = client;
        using var __ = http;

        await client.GetEntitiesAsync("demo.uav-a", 2, "a+b/c=", Ct);

        Assert.Equal("?providerId=demo.uav-a&limit=2&cursor=a%2Bb%2Fc%3D", Assert.Single(handler.Requests).Uri.Query);
    }

    [Fact]
    public async Task Every_async_method_honours_a_pre_cancelled_token_without_sending()
    {
        var (client, handler, http) = Create((_, _) => FakeHandler.Json(HttpStatusCode.OK, FakeHandler.SystemInfo("1.0")));
        await using var _ = client;
        using var __ = http;
        using var cancelled = new CancellationTokenSource();
        await cancelled.CancelAsync();
        var token = cancelled.Token;

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => client.GetSystemInfoAsync(token));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => client.GetCatalogAsync(true, token));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => client.GetSignalsAsync(cancellationToken: token));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => client.GetSignalAsync("a.level", cancellationToken: token));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => client.GetEntitiesAsync(cancellationToken: token));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => client.GetEntityAsync("demo.uav-a", "unit-a", token));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => client.GetReportsAsync(cancellationToken: token));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => client.GetReportAsync("a.overview", cancellationToken: token));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => client.QueryCurrentSignalsAsync([Level], token));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () => await client.EnumerateSignalsAsync(cancellationToken: token).ToListAsync(token));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () => await client.EnumerateEntitiesAsync(cancellationToken: token).ToListAsync(token));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => client.ConnectAsync(token));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => client.DisconnectAsync(token));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => client.SubscribeSignalsAsync([Level], null, token));

        Assert.Equal(0, handler.Count);
    }

    [Fact]
    public async Task Cancellation_during_retry_backoff_is_honoured()
    {
        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        var (client, handler, http) = Create(
            (_, _) =>
            {
                cancel.CancelAfter(TimeSpan.FromMilliseconds(50));
                return new HttpResponseMessage(HttpStatusCode.ServiceUnavailable);
            },
            options => options.RetryBaseDelay = TimeSpan.FromSeconds(20));
        await using var _ = client;
        using var __ = http;

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => client.GetSystemInfoAsync(cancel.Token).WaitAsync(KestrelGateway.HangGuard, Ct));

        Assert.Equal(1, handler.Count);
    }

    [Fact]
    public async Task The_request_timeout_surfaces_as_a_connection_exception()
    {
        var slowHandler = new SlowHandler();
        using var slowHttp = new HttpClient(slowHandler);
        await using var slow = new CommunicationClient(new CommunicationClientOptions { BaseAddress = Base, RequestTimeout = TimeSpan.FromMilliseconds(100) }, slowHttp);

        var error = await Assert.ThrowsAsync<MoavConnectionException>(() => slow.GetSystemInfoAsync(Ct).WaitAsync(KestrelGateway.HangGuard, Ct));

        Assert.IsAssignableFrom<OperationCanceledException>(error.InnerException);
    }

    [Fact]
    public async Task Disposal_is_idempotent_leaves_an_injected_http_client_usable_and_blocks_reuse()
    {
        var (client, handler, http) = Create((_, _) => FakeHandler.Json(HttpStatusCode.OK, FakeHandler.SystemInfo("1.0")));
        using var __ = http;

        await client.DisposeAsync();
        await client.DisposeAsync();
        client.Dispose();

        Assert.Equal(ConnectionStatus.Disposed, client.Status);
        await Assert.ThrowsAsync<ObjectDisposedException>(() => client.GetSystemInfoAsync(Ct));
        await Assert.ThrowsAsync<ObjectDisposedException>(() => client.GetCatalogAsync(cancellationToken: Ct));
        await Assert.ThrowsAsync<ObjectDisposedException>(() => client.GetSignalsAsync(cancellationToken: Ct));
        await Assert.ThrowsAsync<ObjectDisposedException>(async () => await client.EnumerateSignalsAsync(cancellationToken: Ct).ToListAsync(Ct));
        await Assert.ThrowsAsync<ObjectDisposedException>(() => client.GetEntitiesAsync(cancellationToken: Ct));
        await Assert.ThrowsAsync<ObjectDisposedException>(() => client.QueryCurrentSignalsAsync([Level], Ct));
        await Assert.ThrowsAsync<ObjectDisposedException>(() => client.ConnectAsync(Ct));
        await Assert.ThrowsAsync<ObjectDisposedException>(() => client.DisconnectAsync(Ct));
        await Assert.ThrowsAsync<ObjectDisposedException>(() => client.SubscribeSignalsAsync([Level], null, Ct));
        Assert.Throws<ObjectDisposedException>(() => client.ConnectedSystemInfo);

        // The injected HttpClient belongs to the caller and still works.
        using var response = await http.GetAsync(new Uri(Base, "api/v1/system/info"), Ct);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(1, handler.Count);
    }

    [Fact]
    public async Task Subscribing_before_connecting_is_a_usage_error()
    {
        var (client, _, http) = Create((_, _) => FakeHandler.Json(HttpStatusCode.OK, FakeHandler.SystemInfo("1.0")));
        await using var _ = client;
        using var __ = http;

        await Assert.ThrowsAsync<InvalidOperationException>(() => client.SubscribeSignalsAsync([Level], null, Ct));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("relative/")]
    [InlineData("ftp://gateway.test/")]
    public void Options_require_an_absolute_http_base_address(string? address)
    {
        var options = new CommunicationClientOptions { BaseAddress = address is null ? null : new Uri(address, UriKind.RelativeOrAbsolute) };

        Assert.Throws<ArgumentException>(() => new CommunicationClient(options));
    }

    [Fact]
    public void Options_reject_out_of_range_settings()
    {
        Assert.Throws<ArgumentException>(() => new CommunicationClient(new CommunicationClientOptions { BaseAddress = Base, MaxRetryAttempts = 0 }));
        Assert.Throws<ArgumentException>(() => new CommunicationClient(new CommunicationClientOptions { BaseAddress = Base, MaxRetryAttempts = 4 }));
        Assert.Throws<ArgumentException>(() => new CommunicationClient(new CommunicationClientOptions { BaseAddress = Base, RequestTimeout = TimeSpan.Zero }));
        Assert.Throws<ArgumentException>(() => new CommunicationClient(new CommunicationClientOptions { BaseAddress = Base, SubscriptionBufferCapacity = 0 }));
        Assert.Throws<ArgumentException>(() => new CommunicationClient(new CommunicationClientOptions { BaseAddress = Base, ApplicationId = " " }));
    }

    [Theory]
    [InlineData("An unexpected error occurred invoking 'SubscribeSignals' on the server. HubException: DUPLICATE_SUBSCRIPTION: Subscription 'x' already exists.", "DUPLICATE_SUBSCRIPTION", "Subscription 'x' already exists.")]
    [InlineData("LIMIT_EXCEEDED: too many", "LIMIT_EXCEEDED", "too many")]
    [InlineData("Something odd", "INTERNAL_ERROR", "Something odd")]
    public void Hub_error_messages_yield_their_code(string message, string code, string detail)
    {
        Assert.Equal((code, detail), CommunicationClient.ParseHubError(message));
    }

    [Fact]
    public void Reconnect_delays_follow_the_sdk_schedule_with_bounded_jitter()
    {
        var policy = new ReconnectPolicy();
        double[] nominal = [0, 1, 2, 5, 10, 30, 30, 30];

        for (var retry = 0; retry < nominal.Length; retry++)
        {
            var delay = policy.NextRetryDelay(new RetryContext { PreviousRetryCount = retry, ElapsedTime = TimeSpan.Zero });
            Assert.NotNull(delay);
            Assert.InRange(delay.Value.TotalSeconds, nominal[retry] * 0.9, Math.Min(30, nominal[retry] * 1.1));
        }
    }

    [Fact]
    public async Task Dependency_injection_registers_one_client_disposed_with_the_container()
    {
        var services = new ServiceCollection();
        services.AddMoavClient(options => options.BaseAddress = Base);
        ICommunicationClient client;
        await using (var provider = services.BuildServiceProvider())
        {
            client = provider.GetRequiredService<ICommunicationClient>();
            Assert.Same(client, provider.GetRequiredService<ICommunicationClient>());
        }

        Assert.Equal(ConnectionStatus.Disposed, client.Status);
    }

    /// <summary>Advances manual time in small steps, letting continuations run between them.</summary>
    private static async Task AdvanceAsync(FakeTimeProvider clock, TimeSpan total)
    {
        var step = TimeSpan.FromMilliseconds(100);
        for (var advanced = TimeSpan.Zero; advanced < total; advanced += step)
        {
            clock.Advance(total - advanced < step ? total - advanced : step);
            await Task.Delay(TimeSpan.FromMilliseconds(2), Ct);
        }
    }

    private static async Task AdvanceUntilAsync(FakeTimeProvider clock, Task task)
    {
        var deadline = DateTime.UtcNow + KestrelGateway.HangGuard;
        while (!task.IsCompleted)
        {
            Assert.True(DateTime.UtcNow < deadline, "The operation did not finish while manual time advanced.");
            clock.Advance(TimeSpan.FromMilliseconds(100));
            await Task.Delay(TimeSpan.FromMilliseconds(5), Ct);
        }
    }

    /// <summary>A 200 whose JSON body fails with an IOException after the headers (and a few bytes) arrived.</summary>
    private static HttpResponseMessage FailingBody(Action? beforeFailure = null)
    {
        var content = new StreamContent(new FailingStream(beforeFailure));
        content.Headers.ContentType = new MediaTypeHeaderValue("application/json");
        return new HttpResponseMessage(HttpStatusCode.OK) { Content = content };
    }

    private sealed class FailingStream(Action? beforeFailure) : Stream
    {
        private bool started;

        public override bool CanRead => true;

        public override bool CanSeek => false;

        public override bool CanWrite => false;

        public override long Length => throw new NotSupportedException();

        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }

        public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));

        public override int Read(Span<byte> buffer)
        {
            if (!started)
            {
                started = true;
                buffer[0] = (byte)'{';
                return 1;
            }

            beforeFailure?.Invoke();
            throw new IOException("The connection was reset while reading the body.");
        }

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (started)
            {
                beforeFailure?.Invoke();
                cancellationToken.ThrowIfCancellationRequested();
            }

            return ValueTask.FromResult(Read(buffer.Span));
        }

        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
            ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

        public override void Flush()
        {
        }

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    private sealed class StuckHandler(TaskCompletionSource started, Task release) : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            started.TrySetResult();
            await release;
            return FakeHandler.Json(HttpStatusCode.OK, FakeHandler.SystemInfo("1.0"));
        }
    }

    private sealed class SlowHandler : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            throw new InvalidOperationException("unreachable");
        }
    }
}
