using System.Globalization;
using Moav.Client;
using Moav.Contracts.Catalog;

namespace Moav.Load;

internal enum Profile
{
    Interactive,
    Backend,
    Mixed,
}

internal sealed record Rates(double Seconds, double TargetReportsPerSecond, double OfferedReportsPerSecond,
    double GeneratedReportsPerSecond, double AdmittedReportsPerSecond, double PresentObservationsPerSecond,
    double AbsentFieldsPerSecond);

internal sealed record Backpressure(long DelayedReports, long ProducerWaits, long IngestionLost, long DeliveryLost,
    long DeliveryGaps, long SlowConsumers, long QueueOverflow, double MaxIngestionQueueDepth, double MaxRecorderDepth,
    double MaxRecorderLagMs, long RecorderLost, double MaxWorkingSetBytes);

internal sealed record Phase(string Name, bool Passed, List<string> Failures, Rates Rates, Backpressure Backpressure,
    List<Target> Targets, Dictionary<string, Distribution> Client, Dictionary<string, Distribution> Server, object? Overload,
    ShortPages? ShortRawPages = null);

internal sealed record Launch(string Profile, string RateProfile, bool Export, Dictionary<string, string> Settings,
    long SeededReports, List<Phase> Phases, List<ConsumerSummary> Consumers, Reconciliation? Reconciliation,
    List<ExportCounts> Exports, List<object> Timeline, List<string> Failures, List<string> Findings);

internal sealed record PhaseDurations(TimeSpan Sustained, TimeSpan Overload, TimeSpan Recovery, TimeSpan PeakRecovery, TimeSpan SeedSpan);

internal sealed record Options(string WorkDirectory, int Seed, PhaseDurations Durations, bool SeriesQuery, bool Release = false,
    TimeSpan Prefill = default);

/// <summary>One gateway launch: its consumers, phases, queries and end-to-end accounting.</summary>
internal sealed class Run : IAsyncDisposable
{
    public const int SustainedReports = 300;
    public const int PeakReports = 1500;
    private const double RateTolerance = 0.99;

    private readonly Options options;
    private readonly List<Consumers> groups = [];
    private readonly List<ConsumerSummary> summaries = [];
    private readonly List<string> queryFindings = [];
    private readonly Profile profile;
    private readonly bool peak;
    private readonly Collector? collector;
    private IReadOnlyList<SignalDescriptor> signals = [];
    private string entity = "";

    private Run(Options options, Profile profile, bool peak, bool export)
    {
        this.options = options;
        this.profile = profile;
        this.peak = peak;
        collector = export ? new Collector() : null;
    }

    private GatewayProcess Gateway { get; set; } = null!;

    private GatewaySettings Settings { get; set; } = null!;

    private long Seeded { get; set; }

    public static async Task<Run> StartAsync(Options options, Profile profile, bool peak, bool export, int retentionMinutes,
        CancellationToken token)
    {
        var run = new Run(options, profile, peak, export);
        try
        {
            var name = $"{profile}-{(peak ? "peak" : "sustained")}-{Guid.NewGuid():N}";
            var directory = Directory.CreateDirectory(Path.Combine(options.WorkDirectory, name)).FullName;
            // operations.md allows 2,000 streams per connection only under the BFF configuration that backend clients use.
            var ceiling = profile == Profile.Interactive ? 500 : Consumers.BackendStreams;
            // The overload phase's stalled consumer selects 2,000 streams, so every launch with one needs the ceiling.
            if (!peak && options.Durations.Overload > TimeSpan.Zero)
            {
                ceiling = Consumers.BackendStreams;
            }

            run.Settings = new(directory, Path.Combine(directory, "history.db"), peak, run.collector?.Endpoint, retentionMinutes, ceiling);
            var catalog = await Seed.CatalogAsync(token);
            run.Seeded = options.Prefill > TimeSpan.Zero
                ? await Seed.WorkloadAsync(run.Settings.HistoryPath, catalog, options.Prefill,
                    TimeSpan.FromMinutes(retentionMinutes), options.Seed, token)
                : await Seed.HistoryAsync(run.Settings.HistoryPath, catalog, options.Durations.SeedSpan, options.Seed, token);
            run.signals = [.. catalog.Signals.OrderBy(s => s.ReportId.Contains(".slow-", StringComparison.Ordinal))];
            run.entity = catalog.Entities[0].Id;
            var starting = System.Diagnostics.Stopwatch.StartNew();
            run.Gateway = await GatewayProcess.StartAsync(run.Settings,
                options.Prefill > TimeSpan.Zero ? TimeSpan.FromMinutes(20) : TimeSpan.FromSeconds(90), token);
            if (options.Prefill > TimeSpan.Zero)
            {
                // Nothing is received while the gateway restores, so this is also the hole before the measured traffic.
                Console.WriteLine(string.Create(CultureInfo.InvariantCulture,
                    $"gateway ready {starting.Elapsed.TotalSeconds:0} s after the prefill"));
            }
            return run;
        }
        catch
        {
            await run.DisposeAsync();
            throw;
        }
    }

    /// <summary>Connects the profile's clients. Selections are a seeded shuffle of the catalog, fixed for the launch.</summary>
    public async Task ConnectAsync(CancellationToken token)
    {
        var first = await Gateway.NextAsync(token);
        while (first.EpochTicks == 0)
        {
            first = await Gateway.NextAsync(token);
        }

        var definitionPeak = peak ? (Multiplier: 5, Duration: TimeSpan.FromSeconds(10)) : (Multiplier: 1, Duration: TimeSpan.Zero);
        var schedule = new Schedule(first.EpochTicks, definitionPeak.Multiplier, definitionPeak.Duration);
        var shuffled = signals.ToArray();
        new Random(options.Seed).Shuffle(shuffled);
        if (profile is Profile.Interactive or Profile.Mixed)
        {
            groups.Add(await Consumers.InteractiveAsync(Gateway.Address, shuffled, entity, schedule, token));
        }

        if (profile is Profile.Backend or Profile.Mixed)
        {
            groups.Add(await Consumers.BackendAsync(Gateway.Address, shuffled, entity, schedule, token));
        }
    }

    public async Task DisconnectAsync()
    {
        foreach (var group in groups)
        {
            summaries.Add(group.Summarize());
            await group.DisposeAsync();
        }

        groups.Clear();
    }

    /// <summary>A measured window under the supported workload, with concurrent queries; it must reach the rate target.</summary>
    public async Task<Phase> MeasureAsync(string name, TimeSpan duration, int target, CancellationToken token)
    {
        var receipt = new Latencies(1000);
        var queries = new QueryLatencies();
        var start = await Gateway.NextAsync(token);
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(token);
        await using var client = new CommunicationClient(new CommunicationClientOptions { BaseAddress = Gateway.Address });
        var commits = Task.Run(() => Queries.ObserveCommitsAsync(Settings.HistoryPath, queries, stop.Token), CancellationToken.None);
        var reading = Task.Run(() => Queries.RunAsync(client, signals, entity, options.SeriesQuery, queries, stop.Token),
            CancellationToken.None);
        foreach (var group in groups)
        {
            group.Receipt = receipt;
        }

        await Task.Delay(duration, token);
        var end = await Gateway.NextAsync(token);
        var failures = new List<string>();
        foreach (var group in groups)
        {
            group.Receipt = null;
            // By the end of the phase every stream of every client must have delivered, and still be delivering.
            Verdicts.Silent(group.Name, group.SilentStreams(), failures);
        }

        await stop.CancelAsync();
        await Task.WhenAll(commits, reading);

        var rates = RatesBetween(start, end, target);
        CheckRates(rates, failures);
        if (queries.Errors > 0)
        {
            failures.Add($"{queries.Errors} queries failed: {queries.FirstError}");
        }

        if (queries.RetentionRejected > 0)
        {
            queryFindings.Add($"{name}: {queries.RetentionRejected} queries were rejected with CURSOR_RETENTION while retention ran.");
        }

        if (queries.TimedOut > 0)
        {
            queryFindings.Add($"{name}: {queries.TimedOut} queries exceeded the SDK's 30 s request timeout; see the latency rows.");
        }

        var client95 = new Dictionary<string, Distribution>(StringComparer.Ordinal)
        {
            ["admissionToSdkReceipt"] = receipt.Summarize(),
            ["admissionToCommit"] = queries.Commit.Summarize(),
            ["current200"] = queries.Current.Summarize(),
            ["rawPage10000"] = queries.RawPage.Summarize(),
            ["series20x500"] = queries.Aggregate.Summarize(),
            ["parentLookup"] = queries.Parent.Summarize(),
        };
        var shortPages = queries.ShortPages();
        Verdicts.RawPages(name, shortPages, Queries.RawItems, queryFindings);
        List<Target> targets =
        [
            Verdicts.Row("Admission to SDK receipt during concurrent queries", 250, client95["admissionToSdkReceipt"]),
            Verdicts.Row("Normal admission to historical commit", 2000, client95["admissionToCommit"]),
            Verdicts.Row("Current query for 200 signals", 100, client95["current200"]),
            Verdicts.Row("Raw page of 10,000 observations", 500, client95["rawPage10000"], shortPages.Count),
            Verdicts.Row("20 series over one hour, 500 buckets each", 2000, client95["series20x500"]),
            Verdicts.Row("Parent report lookup", 200, client95["parentLookup"]),
        ];
        return new(name, failures.Count == 0, failures, rates, Pressure(start, end), targets, client95, Server(start, end), null,
            shortPages);
    }

    public async Task<Phase> OverloadAsync(TimeSpan duration, CancellationToken token)
    {
        var start = await Gateway.NextAsync(token);
        var result = await Overload.RunAsync(Gateway, signals, entity, duration, token);
        var end = await Gateway.NextAsync(token);
        var rates = RatesBetween(start, end, SustainedReports);
        var pressure = Pressure(start, end);
        var failures = new List<string>();
        var visible = pressure.DelayedReports + pressure.ProducerWaits + pressure.IngestionLost + pressure.DeliveryLost
            + pressure.DeliveryGaps + pressure.SlowConsumers + pressure.QueueOverflow + result.QueriesRefused;
        if (visible == 0)
        {
            failures.Add("Overload produced no visible degradation.");
        }

        if (pressure.MaxWorkingSetBytes > GatewayProcess.HeapLimitBytes)
        {
            failures.Add("The gateway exceeded its 2 GiB memory budget.");
        }

        return new("overload", failures.Count == 0, failures, rates, pressure, [], [], Server(start, end), result);
    }

    /// <summary>The burst window: the first ten seconds of a Peak launch, from the gateway's own counters.</summary>
    public async Task<Phase> PeakBurstAsync(CancellationToken token)
    {
        var receipt = new Latencies(1000);
        foreach (var group in groups)
        {
            group.Receipt = receipt;
        }

        var joined = Gateway.Latest.ProviderSeconds;
        var end = await Gateway.NextAsync(token);
        while (end.ProviderSeconds < 10)
        {
            end = await Gateway.NextAsync(token);
        }

        // Admission may finish after the burst ends: record when the gateway had taken all of it.
        var expected = PeakReports * 10;
        var caught = end;
        while (caught.Counter("moav.ingestion.reports|accepted") < expected && caught.ProviderSeconds < 30)
        {
            caught = await Gateway.NextAsync(token);
        }

        var failures = new List<string>();
        foreach (var group in groups)
        {
            group.Receipt = null;
            Verdicts.Silent(group.Name, group.SilentStreams(), failures);
        }

        var admittedInWindow = end.Counter("moav.ingestion.reports|accepted");
        var offeredAt = end.ProviderSeconds;
        // By now the schedule is past the burst: subtract the sustained reports due since second 10.
        var sustainedSince = (long)((offeredAt - 10) * SustainedReports);
        var rates = new Rates(Math.Round(offeredAt, 2), PeakReports,
            Math.Round((end.Offered - sustainedSince) / 10d, 1),
            Math.Round(Math.Min(expected, end.Emitted - sustainedSince) / 10d, 1),
            Math.Round(Math.Min(expected, admittedInWindow - sustainedSince) / 10d, 1),
            Math.Round(Math.Min(expected, admittedInWindow - sustainedSince) / 10d * 25, 1), 0);
        CheckRates(rates, failures);
        var client = new Dictionary<string, Distribution>(StringComparer.Ordinal)
        {
            ["admissionToSdkReceipt"] = receipt.Summarize(),
        };
        var overload = new
        {
            clientsMeasuredFromProviderSecond = Math.Round(joined, 2),
            allBurstReportsAdmittedByProviderSecond = caught.Counter("moav.ingestion.reports|accepted") >= expected
                ? Math.Round(caught.ProviderSeconds, 2) : (double?)null,
        };
        return new("peak-burst", failures.Count == 0, failures, rates, Pressure(Gateway.Samples()[0], caught), [], client,
            Server(Gateway.Samples()[0], caught), overload);
    }

    /// <summary>Stops the gateway and accounts for every generated report.</summary>
    public async Task<Launch> FinishAsync(List<Phase> phases, CancellationToken token)
    {
        await DisconnectAsync();
        await Gateway.NextAsync(token);
        var final = await Gateway.StopAsync();
        var failures = new List<string>();
        var findings = new List<string>(queryFindings);
        Reconciliation? accounting = null;
        if (final?.Recorder is not { } recorder)
        {
            failures.Add("The gateway did not stop with a final account.");
        }
        else
        {
            var atStop = Gateway.Samples().LastOrDefault(s => s.Stopping);
            var counts = new StopCounts(final.Emitted, (long)final.Counter("moav.ingestion.reports|accepted"),
                (long)final.Counter("moav.ingestion.reports|rejected"), (long)final.Counter("moav.ingestion.lost"),
                atStop is null ? null : (long)atStop.Gauges.GetValueOrDefault("moav.ingestion.queue.depth"), atStop?.Emitted ?? 0,
                recorder.Accepted, recorder.Committed, recorder.Lost, recorder.Unresolved);
            // Rejected reports take an ingestion sequence too.
            var history = HistoryAccounting.Read(Settings.HistoryPath, counts.Accepted + counts.Rejected);
            accounting = Verdicts.Reconcile(counts, history, failures, findings);
            if (history.Missing + counts.IngestionLost > 0)
            {
                // Loss during deliberate overload is expected; the same launch's other phases are supported workload.
                var affected = phases.Where(p => p.Name != "overload" && p.Backpressure.RecorderLost + p.Backpressure.IngestionLost > 0)
                    .Select(p => $"{p.Name} {p.Backpressure.RecorderLost + p.Backpressure.IngestionLost}").ToList();
                if (affected.Count > 0 || phases.All(p => p.Name != "overload"))
                {
                    findings.Add($"History loss under the supported workload (reports lost per phase: "
                        + $"{(affected.Count > 0 ? string.Join(", ", affected) : "none inside a measured window")}). Launch totals: "
                        + $"ingestion {counts.IngestionLost}, recorder {recorder.Lost} lost and {recorder.Unresolved} unresolved of "
                        + $"{counts.Accepted} admitted; {history.Accounted} counted in gap rows.");
                }
            }
        }

        foreach (var summary in summaries)
        {
            Verdicts.Consumer(summary, failures, findings);
        }

        var exports = collector?.Counts() ?? [];
        if (collector is not null && exports.Sum(e => e.Requests) == 0)
        {
            failures.Add("Export was enabled but the collector received nothing.");
        }

        var settings = GatewayProcess.Environment(Settings, Gateway.Address)
            .Where(s => !s.Key.EndsWith("__Path", StringComparison.Ordinal))
            .ToDictionary();
        return new(profile.ToString(), peak ? "Peak" : "Sustained", collector is not null, settings, Seeded, phases,
            [.. summaries], accounting, exports, Timeline(), failures, findings);
    }

    public Sample Latest => Gateway.Latest;

    public async ValueTask DisposeAsync()
    {
        foreach (var group in groups)
        {
            await group.DisposeAsync();
        }

        if (Gateway is not null)
        {
            await Gateway.DisposeAsync();
        }

        collector?.Dispose();
    }

    public List<ConsumerSummary> Consuming() => [.. groups.Select(g => g.Summarize())];

    public static Rates RatesBetween(Sample start, Sample end, double target)
    {
        var seconds = (end.At - start.At).TotalSeconds;
        double PerSecond(double from, double to) => Math.Round((to - from) / seconds, 1);
        return new(Math.Round(seconds, 2), target,
            PerSecond(start.Offered, end.Offered),
            PerSecond(start.Emitted, end.Emitted),
            PerSecond(start.Counter("moav.ingestion.reports|accepted"), end.Counter("moav.ingestion.reports|accepted")),
            PerSecond(start.PresentValues, end.PresentValues),
            PerSecond(start.AbsentValues, end.AbsentValues));
    }

    public static void CheckRates(Rates rates, List<string> failures)
    {
        var floor = rates.TargetReportsPerSecond * RateTolerance;
        if (rates.OfferedReportsPerSecond < floor || rates.GeneratedReportsPerSecond < floor || rates.AdmittedReportsPerSecond < floor)
        {
            failures.Add(string.Create(CultureInfo.InvariantCulture,
                $"Rate below target {rates.TargetReportsPerSecond}/s: offered {rates.OfferedReportsPerSecond}, generated {rates.GeneratedReportsPerSecond}, admitted {rates.AdmittedReportsPerSecond}."));
        }
    }

    private Backpressure Pressure(Sample start, Sample end)
    {
        var window = Gateway.Samples().Where(s => s.At >= start.At && s.At <= end.At).DefaultIfEmpty(end).ToList();
        long Delta(string name) => (long)(end.Counter(name) - start.Counter(name));
        return new(end.Delayed - start.Delayed, Delta("moav.ingestion.queue.producer_waits"), Delta("moav.ingestion.lost"),
            Delta("moav.gateway.delivery.lost"), DeltaPrefix(start, end, "moav.gateway.delivery.gaps"),
            Delta("moav.gateway.delivery.slow_consumers"), Delta("moav.subscription.queue.overflow"),
            window.Max(s => s.Gauges.GetValueOrDefault("moav.ingestion.queue.depth")),
            window.Max(s => s.Recorder?.Depth ?? 0), Math.Round(window.Max(s => s.Recorder?.LagMs ?? 0), 1),
            (end.Recorder?.Lost ?? 0) - (start.Recorder?.Lost ?? 0), window.Max(s => s.WorkingSetBytes));
    }

    private static long DeltaPrefix(Sample start, Sample end, string prefix) =>
        (long)(end.Counters.Where(c => c.Key.StartsWith(prefix, StringComparison.Ordinal)).Sum(c => c.Value)
            - start.Counters.Where(c => c.Key.StartsWith(prefix, StringComparison.Ordinal)).Sum(c => c.Value));

    private Dictionary<string, Distribution> Server(Sample start, Sample end)
    {
        var merged = new Dictionary<string, Latencies>(StringComparer.Ordinal);
        foreach (var sample in Gateway.Samples().Where(s => s.At > start.At && s.At <= end.At))
        {
            foreach (var (key, values) in sample.ServerMs)
            {
                if (!merged.TryGetValue(key, out var latencies))
                {
                    merged[key] = latencies = new Latencies(10);
                }

                values.ForEach(latencies.Add);
            }
        }

        return merged.ToDictionary(m => m.Key, m => m.Value.Summarize(), StringComparer.Ordinal);
    }

    /// <summary>One entry every five seconds: the resource and backlog trend of the launch.</summary>
    private List<object> Timeline()
    {
        var samples = Gateway.Samples();
        var result = new List<object>();
        DateTimeOffset next = default;
        foreach (var s in samples.Where(s => !s.Final))
        {
            if (s.At < next)
            {
                continue;
            }

            next = s.At.AddSeconds(5);
            result.Add(new
            {
                s.At,
                s.ProviderSeconds,
                s.Offered,
                generated = s.Emitted,
                accepted = s.Counter("moav.ingestion.reports|accepted"),
                s.WorkingSetBytes,
                s.HeapBytes,
                s.CommittedBytes,
                s.Gen0,
                s.Gen1,
                s.Gen2,
                s.GcPauseMs,
                s.Threads,
                s.ThreadPoolThreads,
                s.PendingWorkItems,
                connections = s.Gauges.GetValueOrDefault("moav.gateway.hub.connections"),
                subscriptions = s.Gauges.GetValueOrDefault("moav.gateway.subscriptions"),
                s.DatabaseBytes,
                s.WalBytes,
                ingestionDepth = s.Gauges.GetValueOrDefault("moav.ingestion.queue.depth"),
                recorderDepth = s.Recorder?.Depth,
                recorderLagMs = s.Recorder?.LagMs,
                recorderLost = s.Recorder?.Lost,
                deliveryLost = s.Counter("moav.gateway.delivery.lost"),
                gaps = s.Counters.Where(c => c.Key.StartsWith("moav.gateway.delivery.gaps", StringComparison.Ordinal)).Sum(c => c.Value),
            });
        }

        return result;
    }
}
