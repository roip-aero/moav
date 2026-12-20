using System.Net;
using System.Net.Http.Headers;
using Microsoft.AspNetCore.SignalR.Client;
using Microsoft.Extensions.DependencyInjection;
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
        Assert.Equal(ConnectionStatus.Disconnected, client.Status);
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
    [InlineData(HttpStatusCode.InternalServerError)]
    [InlineData(HttpStatusCode.BadGateway)]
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
            : FakeHandler.Json(HttpStatusCode.OK, """{"gatewaySessionId":"gw-000000000001","catalogRevision":"r","items":[]}"""));
        await using var _ = client;
        using var __ = http;

        var result = await client.QueryCurrentSignalsAsync([Level], Ct);

        Assert.Empty(result.Items);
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
        var stamps = new List<DateTime>();
        var (client, _, http) = Create(
            (_, attempt) =>
            {
                lock (stamps)
                {
                    stamps.Add(DateTime.UtcNow);
                }

                if (attempt > 1)
                {
                    return FakeHandler.Json(HttpStatusCode.OK, FakeHandler.SystemInfo("1.0"));
                }

                var response = new HttpResponseMessage(HttpStatusCode.ServiceUnavailable);
                response.Headers.RetryAfter = new RetryConditionHeaderValue(TimeSpan.FromSeconds(1));
                return response;
            });
        await using var _ = client;
        using var __ = http;

        await client.GetSystemInfoAsync(Ct);

        Assert.Equal(2, stamps.Count);
        Assert.True(stamps[1] - stamps[0] >= TimeSpan.FromMilliseconds(900), $"Retried after {stamps[1] - stamps[0]}.");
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

    private sealed class SlowHandler : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            throw new InvalidOperationException("unreachable");
        }
    }
}
