using System.Net;
using System.Text;
using System.Text.RegularExpressions;

namespace Moav.Client.Tests;

/// <summary>
/// Real HTTP to the hosted gateway with two seams on <c>/api/v1/system/info</c>: fail the next requests with a transport error,
/// or rewrite the advertised apiVersion (an incompatible gateway restart). The hub uses its own transport and is unaffected.
/// </summary>
internal sealed partial class InterceptingHandler() : DelegatingHandler(new SocketsHttpHandler())
{
    private int systemInfoRequests;
    private int failuresLeft;
    private string? apiVersionOverride;

    public TimeSpan? RetryAfter { get; set; }

    public bool MissingEndpoint { get; set; }

    public int SystemInfoRequests => Volatile.Read(ref systemInfoRequests);

    public void FailNextSystemInfo(int count) => Volatile.Write(ref failuresLeft, count);

    public void AdvertiseApiVersion(string? apiVersion) => Volatile.Write(ref apiVersionOverride, apiVersion);

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var systemInfo = request.RequestUri!.AbsolutePath.EndsWith("/api/v1/system/info", StringComparison.Ordinal);
        if (systemInfo)
        {
            Interlocked.Increment(ref systemInfoRequests);
            if (MissingEndpoint)
            {
                return FakeHandler.Problem(HttpStatusCode.NotFound, "notFound");
            }

            if (Interlocked.Decrement(ref failuresLeft) >= 0)
            {
                if (RetryAfter is { } delay)
                {
                    var unavailable = new HttpResponseMessage(HttpStatusCode.ServiceUnavailable);
                    unavailable.Headers.RetryAfter = new(delay);
                    return unavailable;
                }

                throw new HttpRequestException("Simulated transport failure.");
            }
        }

        var response = await base.SendAsync(request, cancellationToken);
        if (systemInfo && Volatile.Read(ref apiVersionOverride) is { } apiVersion && response.StatusCode == HttpStatusCode.OK)
        {
            var body = await response.Content.ReadAsStringAsync(cancellationToken);
            response.Content = new StringContent(ApiVersion().Replace(body, $"\"apiVersion\":\"{apiVersion}\""), Encoding.UTF8, "application/json");
        }

        return response;
    }

    [GeneratedRegex("\"apiVersion\":\"[^\"]*\"")]
    private static partial Regex ApiVersion();
}
