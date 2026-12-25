using System.Globalization;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using Moav.Application.History.Models;
using Moav.Contracts.Observations;
using Moav.Contracts.Quality;
using Moav.Contracts.Subscriptions;
using Moav.Infrastructure.Sqlite;

namespace Moav.Load;

/// <summary>
/// Deterministic checks that the harness fails on the defects it claims to detect: each plants a defect in synthetic input,
/// with no gateway and no waiting, and requires the harness's own rule to report it (and to accept the sound counterpart).
/// </summary>
internal static class SelfCheck
{
    private static readonly DateTimeOffset Zero = new(2030, 1, 1, 0, 0, 0, TimeSpan.Zero);
    private static int broken;
    private static int passed;

    /// <returns>The number of checks that did not hold.</returns>
    public static async Task<int> RunAsync()
    {
        (broken, passed) = (0, 0);
        Streams();
        RawPages();
        Stop();
        await HistoryAsync();
        Console.WriteLine($"Self-check: {passed} passed, {broken} failed.");
        return broken;
    }

    private static void Expect(bool holds, string what)
    {
        if (holds)
        {
            passed++;
        }
        else
        {
            broken++;
            Console.Error.WriteLine($"SELF-CHECK FAILED: {what}");
        }
    }

    // B1: a dead stream or client, and one dropped batch excusing everything.
    private static void Streams()
    {
        var intervals = new Dictionary<string, double>(StringComparer.Ordinal) { ["fast"] = 0.2, ["slow"] = 3 };
        StreamTracking Tracking(DeliveryMode mode) => new(mode, intervals, new Schedule(Zero.UtcTicks, 1, TimeSpan.Zero));

        var dead = Tracking(DeliveryMode.Latest);
        Expect(dead.Silent(Zero.AddSeconds(1)) == 2, "a client that received nothing has two silent streams, however short the phase");

        var half = Tracking(DeliveryMode.Latest);
        half.Consume(Batch(1, ("fast", 1, 0)), Zero, null);
        Expect(half.Silent(Zero.AddSeconds(1)) == 1, "a stream that never delivered is silent beside a live one");
        half.Consume(Batch(2, ("slow", 2, 0)), Zero, null);
        Expect(half.Silent(Zero.AddSeconds(1.6)) == 0, "streams within their interval plus margin are not silent");
        Expect(half.Silent(Zero.AddSeconds(2)) == 1, "a fast stream that stops is silent after 1.7 s");
        Expect(half.Silent(Zero.AddSeconds(5)) == 2, "a slow stream that stops is silent after 4.5 s");

        var failures = new List<string>();
        Verdicts.Silent("interactive", half.Silent(Zero.AddSeconds(5)), failures);
        Expect(failures.Count == 1, "a silent stream fails the run");

        // Values 0.2 s apart are owed; the second batch skips 100 of them.
        var lossy = Tracking(DeliveryMode.EveryObservation);
        lossy.Consume(Batch(1, ("fast", 1, 0)), Zero, null);
        lossy.Consume(Batch(3, ("fast", 102, 101 * 0.2)), Zero, null);
        Expect(lossy.Missing == 100, "the skipped values are counted");
        Expect(lossy.Unexplained(new(0, 1, 1)) == 99, "one dropped batch of one observation excuses one value, not 100");
        Expect(lossy.Unexplained(new(100, 0, 0)) == 0, "values the gateway reported lost are explained");
        Expect(lossy.Unexplained(new(0, 0, 0)) == 100, "undisclosed values are unexplained");

        failures.Clear();
        Verdicts.Consumer(new("backend", 1, 1, 1, [], 2, 2, 2, 0, 1, 1, 100, lossy.Unexplained(new(0, 1, 1)), 0, 0, 1, 0, 0, []),
            failures, []);
        Expect(failures.Count == 1, "loss beyond the disclosed amount fails the run");
    }

    // B3: short raw pages.
    private static void RawPages()
    {
        var queries = new QueryLatencies();
        queries.AddRawPage(Queries.RawItems, 10);
        queries.AddRawPage(4000, 10);
        var pages = queries.ShortPages();
        Expect(pages is { Count: 1, Sizes: [4000] }, "a short raw page is counted with its size");
        Expect(queries.RawPage.Summarize().Count == 1, "a short raw page is not a latency sample");
        var findings = new List<string>();
        Verdicts.RawPages("window-1", pages, Queries.RawItems, findings);
        Expect(findings.Count == 1, "a short raw page is a finding");
        Expect(Verdicts.Row("raw", 500, queries.RawPage.Summarize(), pages.Count).Verdict == "incomplete",
            "a row with discarded pages is not a plain pass");
        Expect(Verdicts.Row("raw", 500, queries.RawPage.Summarize()).Verdict == "pass", "a row without discarded pages passes");
        Expect(Verdicts.Row("raw", 5, queries.RawPage.Summarize(), pages.Count).Verdict == "fail", "a miss stays a miss");
    }

    // B2: reports that were never admitted are bounded by the queue depth at stop, and by nothing wider.
    private static void Stop()
    {
        var sound = new Holes(100, 0, 0, 0, 0, 0, 0, 0, true, Zero);
        List<string> Failures(StopCounts counts, Holes history)
        {
            var failures = new List<string>();
            Verdicts.Reconcile(counts, history, failures, []);
            return failures;
        }

        // Depth 10, two in hand and 5 handed over after the sample: 17 may be unadmitted.
        var counts = new StopCounts(117, 100, 0, 0, 10, 112, 100, 100, 0, 0);
        Expect(Failures(counts, sound).Count == 0, "reports queued at stop are explained");
        Expect(Failures(counts with { Generated = 2000, GeneratedAtStop = 1995 }, sound).Count == 1,
            "1,900 unadmitted reports are not explained by a queue of 10");
        Expect(Failures(counts with { QueueDepthAtStop = null }, sound).Count == 1, "an unsampled queue explains nothing");
        Expect(Failures(counts, sound with { Missing = 3, Uncounted = 3 }).Count == 1,
            "committed reports absent from history are unexplained");
    }

    // B2: the history rule, against databases written by the gateway's own store.
    private static async Task HistoryAsync()
    {
        var catalog = await Seed.CatalogAsync(CancellationToken.None);
        var directory = Directory.CreateTempSubdirectory("moav-selfcheck-").FullName;
        var files = 0;
        var random = new Random(1);

        // Reports 10 ms apart. Those in (lostAfter, lostThrough] are lost; the first `counted` of them have gap rows.
        async Task<Holes> CaseAsync(int stored, int lostAfter, int lostThrough, int counted, int coveredThrough,
            (int From, int To)? compacted = null)
        {
            var path = Path.Combine(directory, string.Create(CultureInfo.InvariantCulture, $"case-{++files}.db"));
            static DateTimeOffset At(int sequence) => Zero.AddMilliseconds(sequence * 10);
            using (var store = new SqliteHistoryStore(path))
            {
                await store.SaveCatalogAsync(catalog, CancellationToken.None);
                await store.RecordLifecycleAsync(new("gw-test", RecorderEvent.Started, At(0)), CancellationToken.None);
                await store.WriteBatchAsync(
                    [.. Enumerable.Range(1, stored).Where(i => i <= lostAfter || i > lostThrough)
                        .Select(i => Seed.Occurrence(catalog, "gw-test", i, At(i), random))],
                    CancellationToken.None);
                for (var i = lostAfter + 1; i <= lostAfter + counted; i++)
                {
                    await store.RecordLossAsync(new(new(At(i), At(i).AddTicks(1)), "recordingOverflow", false, 1), CancellationToken.None);
                }

                await store.RecordLifecycleAsync(new("gw-test", RecorderEvent.Checkpoint, At(coveredThrough)), CancellationToken.None);
                if (compacted is var (from, to))
                {
                    await store.RecordLossAsync(new(new(At(from), At(to)), "compacted", true), CancellationToken.None);
                }
            }

            return HistoryAccounting.Read(path, stored);
        }

        try
        {
            var whole = await CaseAsync(1000, 200, 700, 500, 1001);
            Expect(whole is { Missing: 500, Accounted: 500, Undisclosed: 0 }, "a fully counted break is disclosed");
            var under = await CaseAsync(1000, 200, 700, 1, 1001);
            Expect(under is { Accounted: 1, Undisclosed: 499 }, "a gap row counting 1 does not disclose a break of 500");
            var partly = await CaseAsync(1000, 200, 700, 1, 500);
            Expect(partly.Undisclosed == 499, "coverage reaching far into a break claims its lost reports");
            var ended = await CaseAsync(1000, 200, 700, 100, 301);
            Expect(ended is { Accounted: 100, Uncounted: 400, Undisclosed: 0 }, "coverage ending where counting stops answers unknown");
            var outside = await CaseAsync(1000, 200, 700, 0, 201);
            Expect(outside is { Uncounted: 500, Undisclosed: 0 }, "loss outside coverage is uncounted, not claimed");
            var tail = await CaseAsync(1000, 600, 1000, 0, 1001);
            Expect(tail is { Missing: 400, Undisclosed: 400 }, "loss after the last stored report is examined");
            var tailOutside = await CaseAsync(1000, 600, 1000, 0, 601);
            Expect(tailOutside is { Missing: 400, Uncounted: 400 }, "a tail outside coverage is uncounted");
            var hidden = await CaseAsync(1000, 200, 700, 0, 1001, (201, 701));
            Expect(hidden is { Unknown: 500, Accounted: 0, Undisclosed: 0 }, "a compacted row makes a break unknown, not counted");

            var failures = new List<string>();
            var findings = new List<string>();
            Verdicts.Reconcile(new(1000, 1000, 0, 0, 0, 1000, 1000, 500, 500, 0), under, failures, findings);
            Expect(failures.Count == 1, "undisclosed history loss fails the run");
            failures.Clear();
            Verdicts.Reconcile(new(1000, 1000, 0, 0, 0, 1000, 1000, 500, 500, 0), ended, failures, findings);
            Expect(failures.Count == 0 && findings.Count == 1, "uncounted loss outside coverage is reported as a finding");
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            Directory.Delete(directory, true);
        }
    }

    private static SignalBatch Batch(long batchSequence, params (string Signal, long Sequence, double SourceSeconds)[] values)
    {
        var value = JsonSerializer.SerializeToElement(1);
        return new("gw-test", 1, "sub-1", 1, batchSequence,
            [.. values.Select(v => new SignalObservation("demo.benchmark", "entity", v.Signal, "report", $"check-{v.Sequence}", "1", "gw-test",
                v.Sequence, Zero.AddSeconds(v.SourceSeconds), Zero, Zero, value, Availability.Present, Validity.Valid,
                ObservationFlags.None))]);
    }
}
