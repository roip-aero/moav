using System.Collections.Concurrent;
using System.Net;
using System.Text;

namespace Moav.Client.Tests;

/// <summary>Scripted HTTP responses for retry, compatibility and problem-mapping tests. Records every request.</summary>
internal sealed class FakeHandler(Func<HttpRequestMessage, int, HttpResponseMessage> respond) : HttpMessageHandler
{
    private int count;

    public ConcurrentQueue<RecordedRequest> Requests { get; } = new();

    public int Count => Volatile.Read(ref count);

    public static HttpResponseMessage Json(HttpStatusCode status, string json, string mediaType = "application/json") =>
        new(status) { Content = new StringContent(json, Encoding.UTF8, mediaType) };

    public static HttpResponseMessage Problem(HttpStatusCode status, string code, string? extra = null) =>
        Json(status, $$"""{"type":"about:blank","title":"Problem","status":{{(int)status}},"detail":"Something about {{code}}.","code":"{{code}}","traceId":"00-0123456789abcdef0123456789abcdef-0123456789abcdef-01"{{extra}}}""", "application/problem+json");

    public static string SystemInfo(string apiVersion) =>
        $$$"""{"gatewayVersion":"0.1.0","apiVersion":"{{{apiVersion}}}","gatewaySessionId":"gw-000000000001","providerIds":[],"features":[],"limits":{"maxSignalStreamsPerConnection":500,"maxBatchItems":500,"maxBatchDelayMs":50,"maxIncomingReportBytes":262144}}""";

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var body = request.Content is null ? null : await request.Content.ReadAsStringAsync(cancellationToken);
        Requests.Enqueue(new RecordedRequest(request.Method, request.RequestUri!, request.Headers.ToString(), body));
        var attempt = Interlocked.Increment(ref count);
        return respond(request, attempt);
    }
}

internal sealed record RecordedRequest(HttpMethod Method, Uri Uri, string Headers, string? Body);
