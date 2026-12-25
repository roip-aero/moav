using System.Globalization;

namespace Moav.Load;

internal static class Scenarios
{
    /// <summary>
    /// Each profile under sustained load, overload and recovery, then in a peak burst; then the mixed sustained profile again
    /// with OTLP export enabled.
    /// </summary>
    public static async Task MatrixAsync(Options options, bool smoke, int retentionMinutes, List<Launch> launches, CancellationToken token)
    {
        foreach (var profile in Enum.GetValues<Profile>())
        {
            Console.WriteLine($"{profile}: sustained, overload, recovery");
            // Smoke exercises export on one of these launches instead of paying for another one.
            var export = smoke && profile == Profile.Mixed;
            await using (var run = await Run.StartAsync(options, profile, peak: false, export, retentionMinutes, token))
            {
                var phases = new List<Phase>();
                await run.ConnectAsync(token);
                phases.Add(await run.MeasureAsync("sustained", options.Durations.Sustained, Run.SustainedReports, token));
                // The sustained consumers are accounted for first: under overload their loss would be expected.
                await run.DisconnectAsync();
                phases.Add(await run.OverloadAsync(options.Durations.Overload, token));
                await run.ConnectAsync(token);
                phases.Add(await run.MeasureAsync("recovery", options.Durations.Recovery, Run.SustainedReports, token));
                launches.Add(await run.FinishAsync(phases, token));
            }

            // Smoke has a three-minute limit: one burst, on the mixed profile, which holds both client sets.
            if (smoke && profile != Profile.Mixed)
            {
                continue;
            }

            Console.WriteLine($"{profile}: peak burst");
            await using (var run = await Run.StartAsync(options, profile, peak: true, export: false, retentionMinutes, token))
            {
                var phases = new List<Phase>();
                await run.ConnectAsync(token);
                phases.Add(await run.PeakBurstAsync(token));
                if (options.Durations.PeakRecovery > TimeSpan.Zero)
                {
                    phases.Add(await run.MeasureAsync("after-burst", options.Durations.PeakRecovery, Run.SustainedReports, token));
                }

                launches.Add(await run.FinishAsync(phases, token));
            }
        }

        if (smoke)
        {
            return;
        }

        Console.WriteLine("Mixed: sustained with OTLP export");
        await using var exported = await Run.StartAsync(options, Profile.Mixed, peak: false, export: true, retentionMinutes, token);
        await exported.ConnectAsync(token);
        var measured = await exported.MeasureAsync("sustained", options.Durations.Sustained, Run.SustainedReports, token);
        launches.Add(await exported.FinishAsync([measured], token));
    }

    /// <summary>The mixed profile for the whole duration, measured in windows so trends are visible.</summary>
    public static async Task<object> EnduranceAsync(Options options, int retentionMinutes, List<Launch> launches, CancellationToken token)
    {
        var duration = options.Durations.Sustained;
        var window = TimeSpan.FromTicks(Math.Min(duration.Ticks, TimeSpan.FromMinutes(5).Ticks));
        var count = (int)Math.Ceiling(duration / window);
        await using var run = await Run.StartAsync(options, Profile.Mixed, peak: false, export: false, retentionMinutes, token);
        var phases = new List<Phase>();
        var trend = new List<object>();
        await run.ConnectAsync(token);
        // A raw page asks for the last minute of history. A release run fails on a short page, so it first lets that
        // minute exist. Loss during the warm-up still counts: the launch's final account covers it.
        if (options.Release)
        {
            await Task.Delay(Queries.RawWindow, token);
        }

        var remaining = duration;
        for (var i = 0; i < count; i++)
        {
            var length = remaining < window ? remaining : window;
            var phase = await run.MeasureAsync(string.Create(CultureInfo.InvariantCulture, $"window-{i + 1}"), length, Run.SustainedReports, token);
            remaining -= length;
            var sample = run.Latest;
            var consumers = run.Consuming();
            if (sample.WorkingSetBytes > GatewayProcess.HeapLimitBytes)
            {
                phase.Failures.Add("The gateway exceeded its 2 GiB memory budget.");
                phase = phase with { Passed = false };
            }

            phases.Add(phase);
            trend.Add(new
            {
                window = i + 1,
                sample.At,
                sample.WorkingSetBytes,
                sample.HeapBytes,
                sample.Threads,
                sample.ThreadPoolThreads,
                subscriptions = sample.Gauges.GetValueOrDefault("moav.gateway.subscriptions"),
                sample.DatabaseBytes,
                sample.WalBytes,
                recorderLagMs = sample.Recorder?.LagMs,
                recorderDepth = sample.Recorder?.Depth,
                unexplainedMissing = consumers.Sum(c => c.UnexplainedMissing),
                retentionSteps = phase.Server.GetValueOrDefault("moav.history.retention.duration")?.Count ?? 0,
                p95 = phase.Targets.ToDictionary(t => t.Measurement, t => t.P95Ms),
            });
            Console.WriteLine(string.Create(CultureInfo.InvariantCulture,
                $"window {i + 1}/{count}: {phase.Rates.AdmittedReportsPerSecond} reports/s, working set {sample.WorkingSetBytes >> 20} MiB, database {sample.DatabaseBytes >> 20} MiB, WAL {sample.WalBytes >> 20} MiB"));
        }

        launches.Add(await run.FinishAsync(phases, token));
        return new { requestedDuration = duration.ToString("c"), retentionMinutes, windows = trend };
    }
}

internal static class Summary
{
    public static void Print(List<Launch> launches, List<string> failures, List<string> findings)
    {
        foreach (var launch in launches)
        {
            foreach (var phase in launch.Phases)
            {
                Console.WriteLine(string.Create(CultureInfo.InvariantCulture,
                    $"{launch.Profile} {launch.RateProfile}{(launch.Export ? " export" : "")} {phase.Name}: {(phase.Passed ? "ok" : "FAILED")}, admitted {phase.Rates.AdmittedReportsPerSecond}/s of {phase.Rates.TargetReportsPerSecond}/s, history lost {phase.Backpressure.RecorderLost}"));
                foreach (var target in phase.Targets)
                {
                    Console.WriteLine(string.Create(CultureInfo.InvariantCulture,
                        $"    {target.Verdict.ToUpperInvariant(),-12} p95 {target.P95Ms?.ToString(CultureInfo.InvariantCulture) ?? "-"} ms (< {target.TargetMs}) n={target.Count} {target.Measurement}"));
                }
            }
        }

        if (findings.Count > 0)
        {
            Console.WriteLine("FINDINGS (the supported workload was not fully met; the gateway discloses this loss):");
            foreach (var finding in findings)
            {
                Console.WriteLine("  " + finding);
            }
        }

        var passed = findings.Count == 0 ? "PASSED" : "PASSED WITH FINDINGS";
        Console.WriteLine(failures.Count == 0 ? passed + ": no unexplained loss and every supported phase reached its rate." : "FAILED:");
        foreach (var failure in failures)
        {
            Console.WriteLine("  " + failure);
        }
    }
}
