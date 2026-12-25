using System.Diagnostics;
using System.Diagnostics.Metrics;
using System.Reflection;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Moav.Application.History.Recording;
using Moav.Provider.Benchmark;

namespace Moav.Load;

/// <summary>
/// The gateway child process: runs the unmodified gateway entry point and reports what it observes on standard output.
/// Nothing is exported by the sampling; OTLP export stays governed by the gateway's own configuration. Gateway internals
/// (the composed provider and the recorder) are reached by reflection, so a rename fails the run loudly.
/// </summary>
internal sealed class GatewayHost : IObserver<DiagnosticListener>, IObserver<KeyValuePair<string, object?>>, IDisposable
{
    // Loaded by name: the gateway's entry type is also called Program.
    public static Assembly Assembly { get; } = Assembly.Load("Moav.Gateway");

    private readonly Lock gate = new();
    private readonly Lock writing = new();
    private readonly Dictionary<string, double> counters = new(StringComparer.Ordinal);
    private readonly Dictionary<string, double> gauges = new(StringComparer.Ordinal);
    private Dictionary<string, List<double>> server = [];
    private readonly MeterListener meters = new();
    private readonly string historyPath;
    private readonly TaskCompletionSource<IHost> built = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private object? runtime;
    private object? history;
    private BenchmarkProvider? provider;
    private HistoryRecorder? recorder;

    private GatewayHost(string historyPath) => this.historyPath = historyPath;

    public static int Run(string[] args)
    {
        using var host = new GatewayHost(Environment.GetEnvironmentVariable("History__Path") ?? "moav-history.sqlite");
        host.ListenToMeters();
        using var subscription = DiagnosticListener.AllListeners.Subscribe(host);
        using var stop = new CancellationTokenSource();
        var sampler = Task.Run(() => host.SampleAsync(stop.Token));
        var commands = new Thread(host.ReadCommands) { IsBackground = true };
        commands.Start();

        var content = Path.Combine(AppContext.BaseDirectory, "gateway");
        var entry = Assembly.EntryPoint ?? throw new InvalidOperationException("No gateway entry point.");
        string[] gatewayArgs = ["--contentRoot", content, "--applicationName", "Moav.Gateway", .. args];
        var exit = (int)entry.Invoke(null, [gatewayArgs])!;

        stop.Cancel();
        sampler.GetAwaiter().GetResult();
        host.Write(final: true);
        return exit;
    }

    public void OnNext(DiagnosticListener value)
    {
        if (value.Name == "Microsoft.Extensions.Hosting")
        {
            value.Subscribe(this);
        }
    }

    public void OnNext(KeyValuePair<string, object?> value)
    {
        if (value.Key == "HostBuilt" && value.Value is IHost host)
        {
            built.TrySetResult(host);
        }
    }

    public void OnCompleted()
    {
    }

    public void OnError(Exception error)
    {
    }

    public void Dispose() => meters.Dispose();

    private void ReadCommands()
    {
        while (Console.In.ReadLine() is { } line)
        {
            if (line == "stop")
            {
                break;
            }
        }

        // "stop", or the harness went away. The queue depth sampled here bounds what may be left unadmitted.
        var host = built.Task.GetAwaiter().GetResult();
        Write(final: false, stopping: true);
        host.Services.GetRequiredService<IHostApplicationLifetime>().StopApplication();
    }

    private void ListenToMeters()
    {
        meters.InstrumentPublished = (instrument, listener) =>
        {
            if (instrument.Meter.Name.StartsWith("Moav.", StringComparison.Ordinal) || instrument.Name == "http.server.request.duration")
            {
                listener.EnableMeasurementEvents(instrument);
            }
        };
        meters.SetMeasurementEventCallback<long>((instrument, value, tags, _) => Record(instrument, value, tags));
        meters.SetMeasurementEventCallback<int>((instrument, value, tags, _) => Record(instrument, value, tags));
        meters.SetMeasurementEventCallback<double>((instrument, value, tags, _) => Record(instrument, value, tags));
        meters.Start();
    }

    private void Record(Instrument instrument, double value, ReadOnlySpan<KeyValuePair<string, object?>> tags)
    {
        var name = instrument.Name;
        string? label = null;
        foreach (var tag in tags)
        {
            if (tag.Key is "moav.outcome" or "moav.query" or "moav.database" or "http.route")
            {
                label = tag.Value?.ToString();
            }
        }

        var key = label is null ? name : $"{name}|{label}";
        lock (gate)
        {
            if (instrument.IsObservable)
            {
                gauges[key] = value;
            }
            else if (name is "http.server.request.duration" or "moav.history.query.duration" or "moav.history.batch.duration"
                or "moav.history.retention.duration")
            {
                if (!server.TryGetValue(key, out var values))
                {
                    server[key] = values = [];
                }

                values.Add(Math.Round(value * 1000, 3));
            }
            else if (!name.EndsWith(".wait", StringComparison.Ordinal) && !name.EndsWith(".latency", StringComparison.Ordinal))
            {
                counters[key] = counters.GetValueOrDefault(key) + value;
            }
        }
    }

    private async Task SampleAsync(CancellationToken stop)
    {
        try
        {
            var host = await built.Task.WaitAsync(stop);
            var assembly = Assembly;
            runtime = host.Services.GetRequiredService(assembly.GetType("Moav.Gateway.Runtime.GatewayRuntime", true)!);
            history = host.Services.GetRequiredService(assembly.GetType("Moav.Gateway.Runtime.HistoryRuntime", true)!);
            using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(500));
            while (await timer.WaitForNextTickAsync(stop))
            {
                Write(final: false);
            }
        }
        catch (OperationCanceledException)
        {
        }
    }

    private static object? Member(object target, string name)
    {
        const BindingFlags Any = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
        var type = target.GetType();
        if (type.GetProperty(name, Any) is { } property)
        {
            return property.GetValue(target);
        }

        var field = type.GetField(name, Any) ?? throw new MissingFieldException(type.FullName, name);
        return field.GetValue(target);
    }

    private void Write(bool final, bool stopping = false)
    {
        // The sampler and the stop command both write.
        lock (writing)
        {
            Observe(final, stopping);
        }
    }

    private void Observe(bool final, bool stopping)
    {
        if (runtime is null)
        {
            return;
        }

        provider ??= Member(runtime, "Provider") is { } composed ? (BenchmarkProvider)Member(composed, "Lifecycle")! : null;
        recorder ??= (HistoryRecorder?)Member(history!, "Recorder");
        DateTimeOffset? epoch = provider is not null && Member(provider, "run") is { } run ? (DateTimeOffset)Member(run, "epoch")! : null;

        // In the stopping sample the queue is read after the source count: emitted minus admitted at that moment is then at
        // most the depth plus the reports in hand.
        var atStop = stopping ? provider?.GetStatistics() : null;
        if (!final)
        {
            lock (gate)
            {
                gauges.Clear();
            }

            meters.RecordObservableInstruments();
        }

        var memory = GC.GetGCMemoryInfo();
        using var process = Process.GetCurrentProcess();
        var threads = process.Threads.Count;
        var database = new FileInfo(historyPath);
        var databaseBytes = database.Exists ? database.Length : 0;
        var wal = new FileInfo(historyPath + "-wal");
        var walBytes = wal.Exists ? wal.Length : 0;
        var status = recorder?.Status;
        // Time, source counts and meter counts are compared with each other, so they are read together, after the slow reads.
        var now = DateTimeOffset.UtcNow;
        var statistics = atStop ?? provider?.GetStatistics();
        Sample sample;
        lock (gate)
        {
            sample = new Sample
            {
                At = now,
                ProviderSeconds = epoch is { } start ? (now - start).TotalSeconds : -1,
                EpochTicks = epoch?.UtcTicks ?? 0,
                Offered = statistics?.Offered ?? 0,
                Emitted = statistics?.Emitted ?? 0,
                Delayed = statistics?.Delayed ?? 0,
                PresentValues = statistics?.PresentValues ?? 0,
                AbsentValues = statistics?.AbsentValues ?? 0,
                Counters = new(counters, StringComparer.Ordinal),
                Gauges = new(gauges, StringComparer.Ordinal),
                Recorder = status is null ? null : new(status.Accepted, status.Committed, status.Lost, status.Unresolved,
                    status.Depth, status.Lag.TotalMilliseconds, status.Retries, status.Failures),
                WorkingSetBytes = Environment.WorkingSet,
                HeapBytes = GC.GetTotalMemory(false),
                CommittedBytes = memory.TotalCommittedBytes,
                Gen0 = GC.CollectionCount(0),
                Gen1 = GC.CollectionCount(1),
                Gen2 = GC.CollectionCount(2),
                GcPauseMs = GC.GetTotalPauseDuration().TotalMilliseconds,
                Threads = threads,
                ThreadPoolThreads = ThreadPool.ThreadCount,
                PendingWorkItems = ThreadPool.PendingWorkItemCount,
                DatabaseBytes = databaseBytes,
                WalBytes = walBytes,
                ServerMs = server,
                Stopping = stopping,
                Final = final,
            };
            server = [];
        }

        // One write per line: the console logger shares this stream.
        Console.Out.Write(Sample.Prefix + JsonSerializer.Serialize(sample) + Environment.NewLine);
        Console.Out.Flush();
    }
}
