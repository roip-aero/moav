namespace Moav.Load;

internal sealed record Target(string Measurement, double TargetMs, double? P95Ms, long Count, string Verdict);

/// <summary>Raw pages that came back with fewer observations than asked for. They are not latency samples.</summary>
internal sealed record ShortPages(int Count, int[] Sizes);

/// <summary>
/// What the gateway and its source counted when it stopped. <c>QueueDepthAtStop</c> is the ingestion queue depth sampled as
/// the stop was requested (null when not sampled), <c>GeneratedAtStop</c> the reports the source had handed over by then.
/// </summary>
internal sealed record StopCounts(long Generated, long Accepted, long Rejected, long IngestionLost, long? QueueDepthAtStop,
    long GeneratedAtStop, long RecorderAccepted, long RecorderCommitted, long RecorderLost, long RecorderUnresolved);

internal sealed record Reconciliation(StopCounts Counts, long NotYetAdmittedAtStop, long NotYetAdmittedBound, Holes History);

/// <summary>
/// The rules that turn measurements into failures and findings. They are pure, so <see cref="SelfCheck"/> can show each one
/// firing on the defect it guards against.
/// </summary>
internal static class Verdicts
{
    /// <summary>One report can be held by the pump and one by the processor, outside the ingestion queue.</summary>
    private const int ReportsInHand = 2;

    public static Target Row(string measurement, double target, Distribution distribution, int discarded = 0)
    {
        var verdict = distribution.P95 is not { } p95 ? "not measured" : p95 < target ? "pass" : "fail";
        // A percentile over only the answers that were complete cannot pass the row.
        if (discarded > 0 && verdict == "pass")
        {
            verdict = "incomplete";
        }

        return new(measurement, target, distribution.P95, distribution.Count, verdict);
    }

    public static void RawPages(string phase, ShortPages pages, int requested, List<string> findings)
    {
        if (pages.Count > 0)
        {
            findings.Add($"{phase}: {pages.Count} raw pages were short of {requested} observations (smallest {pages.Sizes.Min()}, "
                + $"largest {pages.Sizes.Max()}) and are not in the latency row. History held less than that for the queried minute.");
        }
    }

    public static void Silent(string group, int streams, List<string> failures)
    {
        if (streams > 0)
        {
            failures.Add($"Unexplained loss in the {group} group: {streams} live streams delivered nothing or went quiet.");
        }
    }

    public static void Consumer(ConsumerSummary summary, List<string> failures, List<string> findings)
    {
        if (summary.UnexplainedMissing > 0 || summary.OutOfOrder > 0 || summary.Failures.Length > 0)
        {
            failures.Add($"Unexplained loss in the {summary.Group} group: missing {summary.UnexplainedMissing} beyond what was "
                + $"disclosed, out of order {summary.OutOfOrder}, failed handles {summary.Failures.Length}.");
        }

        Silent(summary.Group, (int)summary.StalledStreams, failures);
        if (summary.MissingObservations > 0 || summary.ClosedByGap > 0 || summary.DroppedBatches > 0)
        {
            findings.Add($"Disclosed delivery loss in the {summary.Group} group under the supported workload: missing "
                + $"{summary.MissingObservations}, dropped batches {summary.DroppedBatches}, closed subscriptions {summary.ClosedByGap}.");
        }

        if (summary.Observations == 0)
        {
            failures.Add($"The {summary.Group} group received nothing.");
        }
    }

    /// <summary>Accounts for every generated report, in memory and in the stopped database.</summary>
    public static Reconciliation Reconcile(StopCounts counts, Holes history, List<string> failures, List<string> findings)
    {
        var notYet = counts.Generated - counts.Accepted - counts.Rejected - counts.IngestionLost;
        // Queued or in hand at the stop, plus whatever the source handed over after that sample.
        var bound = counts.QueueDepthAtStop is { } depth ? depth + ReportsInHand + counts.Generated - counts.GeneratedAtStop : 0;
        if (counts.Rejected != 0)
        {
            failures.Add($"{counts.Rejected} reports were rejected.");
        }

        if (counts.RecorderAccepted != counts.Accepted
            || counts.RecorderCommitted + counts.RecorderLost + counts.RecorderUnresolved != counts.RecorderAccepted)
        {
            failures.Add("Unexplained loss: recorder counts do not add up to the admitted reports.");
        }

        if (counts.QueueDepthAtStop is null)
        {
            failures.Add("The ingestion queue was not sampled at stop, so reports not yet admitted cannot be bounded.");
        }
        else if (notYet < 0 || notYet > bound)
        {
            failures.Add($"Unexplained loss: {notYet} generated reports were never admitted; the queue at stop explains at most {bound}.");
        }

        if (history.Undisclosed > 0)
        {
            failures.Add($"Unexplained loss: history claims {history.Undisclosed} missing reports as complete "
                + $"({history.Missing} missing, {history.Accounted} counted in gap rows).");
        }

        if (history.Missing > counts.RecorderLost + counts.RecorderUnresolved + counts.Rejected)
        {
            failures.Add($"Unexplained loss: {history.Missing} reports are not in history, but the recorder gave up only "
                + $"{counts.RecorderLost + counts.RecorderUnresolved}.");
        }

        if (counts.IngestionLost > history.IngestionCounted)
        {
            var text = $"{counts.IngestionLost - history.IngestionCounted} ingestion losses are not counted in any gap row";
            if (history.CleanStop)
            {
                failures.Add($"Unexplained loss: {text}, and a clean stop was recorded.");
            }
            else
            {
                findings.Add(text + "; no clean stop was recorded.");
            }
        }

        if (history.Uncounted + history.Unknown > 0)
        {
            var end = history.CoverageEnd?.ToString("O") ?? "nowhere (none recorded)";
            findings.Add($"History does not count {history.Uncounted + history.Unknown} of {history.Missing} missing reports: "
                + $"{history.Uncounted} lie outside recorded coverage and {history.Unknown} under compacted or uncertain gap rows. "
                + $"Recorded coverage ends at {end}. Queries there answer unknown.");
        }

        return new(counts, notYet, bound, history);
    }
}
