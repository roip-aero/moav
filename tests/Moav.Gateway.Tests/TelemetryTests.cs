using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Text.Json;

namespace Moav.Gateway.Tests;

public sealed class TelemetryTests : IClassFixture<GatewayFactory>, IDisposable
{
    private const string AspNetCoreActivitySource = "Microsoft.AspNetCore";

    private readonly GatewayFactory _factory;
    private readonly ConcurrentDictionary<string, Activity> _started = new(StringComparer.Ordinal);
    private readonly ActivityListener _listener;

    public TelemetryTests(GatewayFactory factory)
    {
        _factory = factory;
        _listener = new ActivityListener
        {
            ShouldListenTo = source => source.Name == AspNetCoreActivitySource,
            Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllDataAndRecorded,
            ActivityStarted = activity => _started[activity.Id!] = activity,
        };
        ActivitySource.AddActivityListener(_listener);
    }

    [Fact]
    public async Task Request_produces_a_server_activity_with_a_w3c_trace_id()
    {
        using var client = _factory.CreateClient();

        var activityId = await RequestActivityIdAsync(client, traceParent: null);

        var activity = Assert.Contains(activityId, _started);
        Assert.Equal(ActivityIdFormat.W3C, activity.IdFormat);
        Assert.Equal(ActivityKind.Server, activity.Kind);
        var traceId = activity.TraceId.ToHexString();
        Assert.Matches("^[0-9a-f]{32}$", traceId);
        Assert.NotEqual(new string('0', 32), traceId);
        Assert.StartsWith($"00-{traceId}-", activityId, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Incoming_w3c_trace_context_is_continued()
    {
        const string callerTraceId = "4bf92f3577b34da6a3ce929d0e0e4736";
        const string callerSpanId = "00f067aa0ba902b7";
        using var client = _factory.CreateClient();

        var activityId = await RequestActivityIdAsync(client, $"00-{callerTraceId}-{callerSpanId}-01");

        var activity = Assert.Contains(activityId, _started);
        Assert.Equal(callerTraceId, activity.TraceId.ToHexString());
        Assert.Equal(callerSpanId, activity.ParentSpanId.ToHexString());
    }

    public void Dispose() => _listener.Dispose();

    // Requests a unique unknown route; the problem details "traceId" carries the server activity id.
    private static async Task<string> RequestActivityIdAsync(HttpClient client, string? traceParent)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, new Uri($"/trace-probe/{Guid.NewGuid():N}", UriKind.Relative));
        if (traceParent is not null)
        {
            request.Headers.Add("traceparent", traceParent);
        }

        using var response = await client.SendAsync(request, TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        var text = await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);
        using var problem = JsonDocument.Parse(text);
        var activityId = problem.RootElement.GetProperty("traceId").GetString();
        Assert.False(string.IsNullOrEmpty(activityId));
        return activityId;
    }
}
