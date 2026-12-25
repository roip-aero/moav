using System.Collections.Concurrent;
using System.Globalization;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Time.Testing;
using Moav.Contracts.Requests;
using Moav.Contracts.Serialization;

namespace Moav.Gateway.Tests.Demo;

/// <summary>
/// The gateway with the combined synthetic adapter, recorded history and a real request ledger, driven through its public
/// API. With a manual clock a source produces only when it is stepped, so every count is exact.
/// </summary>
internal sealed class DemoGateway : ProviderGatewayFactory
{
    public const string A = "demo.uav-a";
    public const string B = "demo.uav-b";
    public const string Station = "demo.station";

    public static readonly DateTimeOffset Epoch = new(2030, 1, 1, 0, 0, 0, TimeSpan.Zero);

    private int submissions;

    private DemoGateway(FakeTimeProvider? clock, Dictionary<string, string?> overrides)
        : base(overrides) => Clock = clock;

    /// <summary>Null when the gateway runs on real time.</summary>
    public FakeTimeProvider? Clock { get; }

    public ConcurrentQueue<string> Warnings { get; } = new();

    public HttpClient Http { get; private set; } = null!;

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    public static async Task<DemoGateway> StartAsync(bool manualClock, params (string Key, string Value)[] settings)
    {
        var overrides = new Dictionary<string, string?>
        {
            ["Provider:Type"] = "Demo",
            ["Provider:IntervalMs"] = 1000.ToString(CultureInfo.InvariantCulture),
            ["History:Enabled"] = "true",
            ["History:BatchSize"] = "1",
        };
        foreach (var (key, value) in settings)
        {
            overrides[key] = value;
        }

        var gateway = new DemoGateway(manualClock ? new FakeTimeProvider(Epoch) : null, overrides);
        try
        {
            await gateway.WaitUntilReadyAsync();
            gateway.Http = gateway.CreateClient();
            return gateway;
        }
        catch
        {
            await gateway.DisposeAsync();
            throw;
        }
    }

    public static Uri Route(string path) => new("/api/v1/" + path, UriKind.Relative);

    public async Task<T> GetAsync<T>(string path) =>
        (await Http.GetFromJsonAsync<T>(Route(path), MoavJson.Options, Token))!;

    public async Task<T> PostAsync<T>(string path, object body)
    {
        using var response = await Http.PostAsJsonAsync(Route(path), body, MoavJson.Options, Token);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return (await response.Content.ReadFromJsonAsync<T>(MoavJson.Options, Token))!;
    }

    /// <summary>A submission with a fresh idempotency key.</summary>
    public SubmitRequest Request(string providerId, string operationId, object? input = null, string? entityId = null,
        int? timeoutMs = null) =>
        new(providerId, operationId, 1, $"demo-{Interlocked.Increment(ref submissions)}",
            JsonSerializer.SerializeToElement(input ?? new { }), entityId, TimeoutMs: timeoutMs);

    public Task<HttpResponseMessage> SubmitRawAsync(SubmitRequest request) =>
        Http.PostAsJsonAsync(Route("requests"), request, MoavJson.Options, Token);

    public async Task<string> SubmitAsync(SubmitRequest request)
    {
        using var response = await SubmitRawAsync(request);
        Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
        return (await response.Content.ReadFromJsonAsync<RequestAccepted>(MoavJson.Options, Token))!.RequestId;
    }

    public async Task<RequestDetail> WaitForStatusAsync(string requestId, RequestStatus status)
    {
        RequestDetail detail = null!;
        await UntilAsync(
            async () =>
            {
                detail = await GetAsync<RequestDetail>($"requests/{requestId}");
                return detail.Status == status || detail.Outcome is not null;
            },
            $"request {requestId} to be {status}");
        Assert.Equal(status, detail.Status);
        return detail;
    }

    /// <summary>Submits one simulation control and requires it to succeed. The controls of a source share a prefix.</summary>
    public async Task ControlAsync(string providerId, string control, object? input = null)
    {
        var prefix = providerId switch
        {
            A => "a.sim.",
            B => "b.sim.",
            _ => "station.sim.",
        };
        await WaitForStatusAsync(await SubmitAsync(Request(providerId, prefix + control, input)), RequestStatus.Succeeded);
    }

    public static Task UntilAsync(Func<Task<bool>> condition, string what) =>
        Eventually.TrueAsync(condition, what, StartupGuard);

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        base.ConfigureWebHost(builder);
        builder.ConfigureLogging(logging => logging.AddProvider(new Capture(Warnings)));
        if (Clock is { } clock)
        {
            builder.ConfigureTestServices(services => services.AddSingleton<TimeProvider>(clock));
        }
    }

    private sealed class Capture(ConcurrentQueue<string> warnings) : ILoggerProvider, ILogger
    {
        public ILogger CreateLogger(string categoryName) => this;

        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => logLevel >= LogLevel.Warning;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            if (IsEnabled(logLevel))
            {
                warnings.Enqueue(formatter(state, exception));
            }
        }

        public void Dispose()
        {
        }
    }
}
