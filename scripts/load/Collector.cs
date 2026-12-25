using System.Globalization;
using System.Net;
using System.Net.Sockets;

namespace Moav.Load;

internal sealed record ExportCounts(string Path, long Requests, long Bytes);

/// <summary>A loopback OTLP/HTTP sink: it accepts and counts exports and keeps none of their content.</summary>
internal sealed class Collector : IDisposable
{
    private readonly HttpListener listener = new();
    private readonly Lock gate = new();
    private readonly Dictionary<string, (long Requests, long Bytes)> received = new(StringComparer.Ordinal);

    public Collector()
    {
        int port;
        using (var probe = new TcpListener(IPAddress.Loopback, 0))
        {
            probe.Start();
            port = ((IPEndPoint)probe.LocalEndpoint).Port;
        }

        Endpoint = $"http://localhost:{port.ToString(CultureInfo.InvariantCulture)}";
        listener.Prefixes.Add(Endpoint + "/");
        listener.Start();
        _ = AcceptAsync();
    }

    public string Endpoint { get; }

    public List<ExportCounts> Counts()
    {
        lock (gate)
        {
            return [.. received.Select(r => new ExportCounts(r.Key, r.Value.Requests, r.Value.Bytes))];
        }
    }

    public void Dispose() => listener.Close();

    private async Task AcceptAsync()
    {
        try
        {
            while (listener.IsListening)
            {
                var context = await listener.GetContextAsync();
                using var body = new MemoryStream();
                await context.Request.InputStream.CopyToAsync(body);
                lock (gate)
                {
                    var path = context.Request.Url!.AbsolutePath;
                    var (requests, bytes) = received.GetValueOrDefault(path);
                    received[path] = (requests + 1, bytes + body.Length);
                }

                context.Response.StatusCode = 200;
                context.Response.ContentType = "application/x-protobuf";
                context.Response.Close();
            }
        }
        catch (Exception error) when (error is HttpListenerException or ObjectDisposedException or InvalidOperationException or IOException)
        {
            // Closed.
        }
    }
}
