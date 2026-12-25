using System.Text.Json;

namespace Moav.Load;

/// <summary>The loss recorded as tolerable in the smoke run (load-gates.json), in percent.</summary>
internal sealed record LossCeilings(Dictionary<string, double> HistoryLossPercent, double DeliveryLossPercent)
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { RespectRequiredConstructorParameters = true };

    public static LossCeilings Read() =>
        JsonSerializer.Deserialize<LossCeilings>(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "load-gates.json")), Json)!;
}

/// <summary>
/// What makes a job red beyond unexplained loss: any supported-workload loss or missed target in a release run, and loss
/// above the recorded ceiling in smoke. Overload is deliberate and never counts. Pure, like <see cref="Verdicts"/>.
/// </summary>
internal static class Gates
{
    private const string Overload = "overload";
    private const string Burst = "peak-burst";

    /// <summary>The longest of the specification's runs that this one does not stand in for.</summary>
    public static string[] NotRun(string mode, TimeSpan completed)
    {
        var endured = mode == "endurance" ? completed : TimeSpan.Zero;
        var missing = new List<string>();
        if (endured < TimeSpan.FromHours(2))
        {
            missing.Add("2-hour retention endurance");
        }

        if (endured < TimeSpan.FromHours(8))
        {
            missing.Add("8-hour release endurance");
        }

        return [.. missing];
    }

    public static void Release(IReadOnlyList<Launch> launches, List<string> failures)
    {
        foreach (var launch in launches)
        {
            var name = $"release: {launch.Profile}/{launch.RateProfile}";
            foreach (var phase in launch.Phases.Where(p => p.Name != Overload))
            {
                foreach (var target in phase.Targets.Where(t => t.Verdict != "pass"))
                {
                    failures.Add($"{name} {phase.Name}: target not met ({target.Verdict}): {target.Measurement}, "
                        + $"p95 {target.P95Ms?.ToString(System.Globalization.CultureInfo.InvariantCulture) ?? "-"} ms.");
                }

                var pressure = phase.Backpressure;
                var lost = pressure.RecorderLost + pressure.IngestionLost + pressure.DeliveryLost;
                if (lost > 0)
                {
                    failures.Add($"{name} {phase.Name}: {lost} reports or observations lost under the supported workload.");
                }
            }

            // Without deliberate overload, anything absent from history was lost under the supported workload, in or
            // between the measured windows.
            if (launch.Phases.All(p => p.Name != Overload) && launch.Reconciliation is { } account
                && account.History.Missing + account.Counts.IngestionLost > 0)
            {
                failures.Add($"{name}: {account.History.Missing} reports missing from history and "
                    + $"{account.Counts.IngestionLost} lost at ingestion.");
            }

            foreach (var c in launch.Consumers.Where(c => c.MissingObservations > 0 || c.ClosedByGap > 0 || c.DroppedBatches > 0))
            {
                failures.Add($"{name}: delivery loss in the {c.Group} group: missing {c.MissingObservations}, "
                    + $"dropped batches {c.DroppedBatches}, closed subscriptions {c.ClosedByGap}.");
            }
        }
    }

    public static void Ceilings(IReadOnlyList<Launch> launches, LossCeilings ceilings, List<string> failures)
    {
        foreach (var launch in launches)
        {
            var name = $"loss ceiling: {launch.Profile}/{launch.RateProfile}";
            void Gate(string what, string key, double lost, double of)
            {
                if (!ceilings.HistoryLossPercent.TryGetValue(key, out var ceiling))
                {
                    failures.Add($"{name}: load-gates.json records no ceiling for {key}.");
                }
                else if (of > 0 && 100 * lost / of > ceiling)
                {
                    failures.Add(string.Create(System.Globalization.CultureInfo.InvariantCulture,
                        $"{name}: {what} lost {100 * lost / of:0.0}% of its reports, above the recorded {ceiling}%."));
                }
            }

            foreach (var phase in launch.Phases.Where(p => p.Name != Overload))
            {
                // The burst's rate is over its ten seconds, not over the longer time the phase watched.
                var admitted = phase.Rates.AdmittedReportsPerSecond * (phase.Name == Burst ? 10 : phase.Rates.Seconds);
                Gate(phase.Name, phase.Name, phase.Backpressure.RecorderLost + phase.Backpressure.IngestionLost, admitted);
            }

            // The recorder can still give reports up after the burst window, or leave them unresolved at the stop.
            if (launch.Phases.Any(p => p.Name == Burst) && launch.Reconciliation is { } account)
            {
                Gate("the peak launch", "peak-launch", account.History.Missing + account.Counts.IngestionLost,
                    account.Counts.Accepted);
            }

            foreach (var c in launch.Consumers)
            {
                var owed = c.Observations + c.MissingObservations;
                if (c.ClosedByGap > 0 || (owed > 0 && 100d * c.MissingObservations / owed > ceilings.DeliveryLossPercent))
                {
                    failures.Add($"{name}: the {c.Group} group missed {c.MissingObservations} of {owed} observations and had "
                        + $"{c.ClosedByGap} subscriptions closed, above the recorded {ceilings.DeliveryLossPercent}%.");
                }
            }
        }
    }
}

internal static class Machine
{
    /// <summary>Windows names the processor in the environment, Linux in /proc/cpuinfo.</summary>
    public static string? Processor() =>
        Processor(Environment.GetEnvironmentVariable("PROCESSOR_IDENTIFIER"),
            File.Exists("/proc/cpuinfo") ? File.ReadLines("/proc/cpuinfo") : []);

    public static string? Processor(string? environment, IEnumerable<string> cpuinfo) =>
        environment ?? cpuinfo.Where(line => line.StartsWith("model name", StringComparison.Ordinal))
            .Select(line => line[(line.IndexOf(':', StringComparison.Ordinal) + 1)..].Trim())
            .FirstOrDefault();
}
