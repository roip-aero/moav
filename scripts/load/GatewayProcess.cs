using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Text.Json;

namespace Moav.Load;

internal sealed record GatewaySettings(string WorkDirectory, string HistoryPath, bool PeakProfile, string? OtlpEndpoint,
    int RetentionMinutes, int StreamCeiling);

/// <summary>Parent side of one gateway child: start, wait for readiness, collect samples, limit, stop.</summary>
internal sealed class GatewayProcess : IAsyncDisposable
{
    public const int Cores = 4;
    public const long HeapLimitBytes = 2L * 1024 * 1024 * 1024;

    private readonly Lock gate = new();
    private readonly List<Sample> samples = [];
    private readonly Process process;
    private readonly StreamWriter log;
    private readonly Task reader;
    private bool stopped;

    private GatewayProcess(Process process, Uri address, StreamWriter log)
    {
        this.process = process;
        this.log = log;
        Address = address;
        reader = Task.Run(ReadAsync);
    }

    public Uri Address { get; }

    /// <param name="settings">The child's configuration.</param>
    /// <param name="readyLimit">How long startup may take; it restores current state from all retained history.</param>
    /// <param name="token">Cancels the start.</param>
    public static async Task<GatewayProcess> StartAsync(GatewaySettings settings, TimeSpan readyLimit, CancellationToken token)
    {
        var port = FreePort();
        var address = new Uri($"http://127.0.0.1:{port.ToString(CultureInfo.InvariantCulture)}/");
        var start = new ProcessStartInfo("dotnet")
        {
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            UseShellExecute = false,
            WorkingDirectory = settings.WorkDirectory,
        };
        start.ArgumentList.Add(typeof(GatewayProcess).Assembly.Location);
        start.ArgumentList.Add("--gateway-child");
        foreach (var (name, value) in Environment(settings, address))
        {
            start.Environment[name] = value;
        }

        if (settings.OtlpEndpoint is null)
        {
            start.Environment.Remove("OTEL_EXPORTER_OTLP_ENDPOINT");
        }

        var process = Process.Start(start) ?? throw new InvalidOperationException("The gateway did not start.");
        var log = new StreamWriter(Path.Combine(settings.WorkDirectory, $"gateway-{port.ToString(CultureInfo.InvariantCulture)}.log"));
        var gateway = new GatewayProcess(process, address, log);
        try
        {
            gateway.Limit(Cores);
            await gateway.WaitReadyAsync(readyLimit, token);
            return gateway;
        }
        catch
        {
            await gateway.DisposeAsync();
            throw;
        }
    }

    /// <summary>The gateway's configuration, also recorded in the result file.</summary>
    public static Dictionary<string, string> Environment(GatewaySettings settings, Uri address)
    {
        var values = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["ASPNETCORE_URLS"] = address.GetLeftPart(UriPartial.Authority),
            ["DOTNET_ENVIRONMENT"] = "Production",
            ["ASPNETCORE_ENVIRONMENT"] = "Production",
            ["DOTNET_PROCESSOR_COUNT"] = Cores.ToString(CultureInfo.InvariantCulture),
            ["DOTNET_GCHeapHardLimit"] = "0x" + HeapLimitBytes.ToString("x", CultureInfo.InvariantCulture),
            ["Provider__Type"] = "Benchmark",
            ["Provider__Profile"] = settings.PeakProfile ? "Peak" : "Sustained",
            ["History__Enabled"] = "true",
            ["History__Path"] = settings.HistoryPath,
            ["History__RetentionMinutes"] = settings.RetentionMinutes.ToString(CultureInfo.InvariantCulture),
            ["Requests__Path"] = Path.Combine(settings.WorkDirectory, "requests.db"),
            // operations.md "Resource ceilings": at least 2,000 selected streams per connection under the BFF configuration.
            ["Ingestion__MaxSignalStreamsPerSubscription"] = settings.StreamCeiling.ToString(CultureInfo.InvariantCulture),
        };
        if (settings.OtlpEndpoint is { } endpoint)
        {
            values["OTEL_EXPORTER_OTLP_ENDPOINT"] = endpoint;
            values["OTEL_EXPORTER_OTLP_PROTOCOL"] = "http/protobuf";
            values["OTEL_METRIC_EXPORT_INTERVAL"] = "2000";
        }

        return values;
    }

    /// <summary>Restricts the gateway to the first <paramref name="cores"/> logical processors.</summary>
    public void Limit(int cores)
    {
        if (OperatingSystem.IsWindows() || OperatingSystem.IsLinux())
        {
            var count = Math.Min(cores, System.Environment.ProcessorCount);
            process.ProcessorAffinity = (nint)((1L << count) - 1);
        }
    }

    public Sample Latest
    {
        get
        {
            lock (gate)
            {
                return samples.Count == 0 ? new Sample() : samples[^1];
            }
        }
    }

    public List<Sample> Samples()
    {
        lock (gate)
        {
            return [.. samples];
        }
    }

    /// <summary>The first sample observed after now.</summary>
    public async Task<Sample> NextAsync(CancellationToken token)
    {
        var after = DateTimeOffset.UtcNow;
        while (true)
        {
            var latest = Latest;
            if (latest.At > after)
            {
                return latest;
            }

            if (process.HasExited)
            {
                throw new InvalidOperationException($"The gateway exited with code {process.ExitCode.ToString(CultureInfo.InvariantCulture)}.");
            }

            await Task.Delay(50, token);
        }
    }

    /// <summary>Stops the host gracefully and returns the final sample, or null when it did not stop in time.</summary>
    public async Task<Sample?> StopAsync()
    {
        if (!stopped)
        {
            stopped = true;
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(40));
            try
            {
                await process.StandardInput.WriteLineAsync("stop");
                await process.StandardInput.FlushAsync(deadline.Token);
                await process.WaitForExitAsync(deadline.Token);
            }
            catch (Exception error) when (error is OperationCanceledException or IOException)
            {
                process.Kill(entireProcessTree: true);
                await process.WaitForExitAsync(CancellationToken.None);
            }

            await reader;
        }

        var latest = Latest;
        return latest.Final ? latest : null;
    }

    public async ValueTask DisposeAsync()
    {
        await StopAsync();
        await log.DisposeAsync();
        process.Dispose();
    }

    private static int FreePort()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        return ((IPEndPoint)listener.LocalEndpoint).Port;
    }

    private async Task ReadAsync()
    {
        while (await process.StandardOutput.ReadLineAsync() is { } line)
        {
            var at = line.IndexOf(Sample.Prefix, StringComparison.Ordinal);
            if (at < 0)
            {
                await log.WriteLineAsync(line);
                continue;
            }

            var sample = JsonSerializer.Deserialize<Sample>(line.AsSpan(at + Sample.Prefix.Length))!;
            lock (gate)
            {
                samples.Add(sample);
            }
        }
    }

    private async Task WaitReadyAsync(TimeSpan limit, CancellationToken token)
    {
        using var http = new HttpClient { BaseAddress = Address, Timeout = TimeSpan.FromSeconds(2) };
        var clock = Stopwatch.StartNew();
        while (clock.Elapsed < limit)
        {
            if (process.HasExited)
            {
                break;
            }

            try
            {
                using var response = await http.GetAsync(new Uri("health/ready", UriKind.Relative), token);
                if (response.IsSuccessStatusCode)
                {
                    return;
                }
            }
            catch (Exception error) when (error is HttpRequestException || (error is TaskCanceledException && !token.IsCancellationRequested))
            {
            }

            await Task.Delay(50, token);
        }

        throw new InvalidOperationException("The gateway did not become ready; see its log in the work directory.");
    }
}
