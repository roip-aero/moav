using System.Collections.Immutable;
using System.Diagnostics;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using Moav.Application;
using Moav.Application.Catalog;
using Moav.Application.History.Contracts;
using Moav.Application.History.Models;
using Moav.Application.History.Recording;
using Moav.Application.Ingestion;
using Moav.Application.Live;
using Moav.Contracts.Catalog;
using Moav.Contracts.Identity;
using Moav.Contracts.Quality;
using Moav.Infrastructure.Sqlite;
using Moav.Provider.Abstractions;

internal static partial class Program
{
    private static readonly CompiledCatalog Catalog = CreateCatalog();

    private static CompiledCatalog CreateCatalog()
    {
        var reports = new List<ReportDescriptor>();
        var signals = new List<SignalDescriptor>();
        foreach (var provider in new[] { "lab.a", "lab.b" })
        {
            for (int i = 0; i < 50; i++)
            {
                string id = $"{provider}.x{i}";
                bool fast = provider == "lab.a";
                reports.Add(new(provider, id, id, "lab.sample", 1, false, fast ? 200 : 1000, [], []));
                for (int j = 0; j < (fast ? 25 : 75); j++)
                {
                    signals.Add(new(provider, $"{id}.s{j}", id, $"/f{j}", LogicalValueType.Int32, "Counter", null, null, null, null, null, null, [], []));
                }
            }
        }
        var schema = JsonSerializer.SerializeToElement(new
        {
            type = "object",
            properties = Enumerable.Range(0, 75).ToDictionary(i => $"f{i}", _ => new { type = "integer" })
        });
        return CatalogCompiler.Compile(new("load-r1",
            [new("lab.a", "Fast", "1", []), new("lab.b", "Slow", "1", [])],
            [], reports, signals, [new("lab.sample", 1, schema)]), "lab.load");
    }

    // Each 200 ms tick includes all fast reports and a fifth of the slow reports.
    // Rotate slow fields in three disjoint groups once per logical second.
    private static IncomingReport Generate(Random random, int tick, int slot)
    {
        bool slow = slot >= 50;
        int index = slow ? slot + 10 * (tick % 5) : slot;
        var report = Catalog.Manifest.Reports[index];
        int start = slow ? 25 * (tick / 5 % 3) : 0;
        var fields = Enumerable.Range(start, 25).ToDictionary(x => $"f{x}", _ => random.Next(10000) + (slow ? 10000 : 0));
        return new IncomingReport(report.ProviderId, null, report.Id, 1, JsonSerializer.SerializeToElement(fields));
    }

    private sealed class Meter(SqliteHistoryStore store) : IHistoryWriter
    {
        public List<double> Commits { get; } = [];
        public long Present { get; private set; }
        public long Absent { get; private set; }
        public async Task<StoragePosition> WriteBatchAsync(ImmutableArray<AcceptedOccurrence> batch, CancellationToken cancellationToken)
        {
            var end = await store.WriteBatchAsync(batch, cancellationToken);
            var now = DateTimeOffset.UtcNow;
            foreach (var item in batch)
            {
                Commits.Add((now - item.Report.ReceivedTimestamp).TotalMilliseconds);
                Present += item.Signals.Count(s => s.Availability == Availability.Present);
                Absent += item.Signals.Count(s => s.Availability == Availability.Absent);
            }
            return end;
        }
    }

    private static async Task Main(string[] args)
    {
        string path = Path.Combine(Path.GetTempPath(), $"load-{Guid.NewGuid():N}.db");
        try
        {
            string mode = "check";
            int seed = 40;
            int? duration = null;
            string? output = null;
            if (args.Length == 1) { mode = args[0]; }
            else
            {
                for (int i = 0; i < args.Length; i += 2)
                {
                    if (i + 1 == args.Length) { throw new ArgumentException($"Missing value for {args[i]}"); }
                    string value = args[i + 1];
                    switch (args[i])
                    {
                        case "--mode" or "-Mode": mode = value; break;
                        case "--seed": seed = int.Parse(value, System.Globalization.CultureInfo.InvariantCulture); break;
                        case "--output": output = value; break;
                        case "--duration-seconds": duration = int.Parse(value, System.Globalization.CultureInfo.InvariantCulture); break;
                        default: throw new ArgumentException($"Unknown option {args[i]}");
                    }
                }
            }
            int seconds = mode switch
            {
                "correctness" or "check" when duration is null => 3,
                "probe" when duration is null => 20,
                "measure-default" or "measure" or "sustained" when duration is null or 900 => 900,
                _ => throw new ArgumentException("Use --mode correctness or --mode sustained --duration-seconds 900")
            };
            await Run(path, seconds, new RecordingOptions().Capacity, seed, output);
        }
        catch (Exception ex) { Console.Error.WriteLine(ex); Environment.ExitCode = 1; }
        finally
        {
            File.Delete(path);
            File.Delete(path + "-wal");
            File.Delete(path + "-shm");
        }
    }

    private static async Task Run(string path, int seconds, int capacity, int seed, string? output)
    {
        using var store = new SqliteHistoryStore(path);
        await store.SaveCatalogAsync(Catalog.Manifest, default);
        await store.RecordLifecycleAsync(new("load", RecorderEvent.Started, DateTimeOffset.UtcNow), default);
        using var db = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = path, Pooling = false }.ToString());
        db.Open();
        long Scalar(string sql)
        {
            using var cmd = db.CreateCommand();
            cmd.CommandText = sql;
            return (long)cmd.ExecuteScalar()!;
        }
        var options = new IngestionOptions { ChannelCapacity = 256 };
        var time = TimeProvider.System;
        var live = new LiveState(Catalog, time, options);
        var meter = new Meter(store);
        bool check = seconds == 3;
        await using var recorder = new HistoryRecorder(meter, time, new(Capacity: capacity) { ShutdownTimeout = TimeSpan.FromSeconds(60) });
        var processor = new IngestionProcessor(Catalog, live, time, options, new(16), "load", recorder: recorder);
        var channel = new IngestionChannel(options);
        var worker = processor.RunAsync(channel.Reader, default);
        var random = new Random(seed);
        var samples = new List<object>();
        var current = new List<double>();
        var raw = new List<double>();
        var parent = new List<double>();
        var keys = Catalog.Manifest.Signals.Take(200).Select(s => new StreamKey(s.ProviderId, null, s.Id)).ToArray();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(seconds + 120));
        var clock = Stopwatch.StartNew();
        var reads = Task.Run(async () =>
        {
            for (int t = 2; t < seconds; t += 2)
            {
                await Pace(t);
                var status = recorder.Status;
                var wal = new FileInfo(path + "-wal");
                samples.Add(new
                {
                    t,
                    elapsed = clock.ElapsedMilliseconds,
                    channel.Depth,
                    recording = status.Depth,
                    status.InFlight,
                    status.Committed,
                    status.Lost,
                    lagMs = status.Lag.TotalMilliseconds,
                    workingSet = Environment.WorkingSet,
                    wal = wal.Exists ? wal.Length : 0,
                    bytes = new FileInfo(path).Length
                });
                var timer = Stopwatch.StartNew();
                var states = live.Query(keys);
                current.Add(timer.Elapsed.TotalMilliseconds);
                Require(states.Select(s => s.SignalId).SequenceEqual(keys.Select(k => k.Id)), "snapshot order");
                // The first eight fast reports yield 1,000 observations/s.
                // Wait for eleven seconds of commits before requesting a full page.
                if (status.Committed < 3300) { continue; }
                timer.Restart();
                var page = await store.QuerySignalsAsync(
                    new([.. keys], DateTimeOffset.UnixEpoch, DateTimeOffset.MaxValue, HistoryClock.Received), timeout.Token);
                raw.Add(timer.Elapsed.TotalMilliseconds);
                Require(page.Series.Sum(s => s.Items.Length) == 10000, "raw size");
                string reference = page.Series[^1].Items[^1].Observation.ObservationRef;
                timer.Restart();
                var found = await store.LookupParentAsync(reference, timeout.Token);
                parent.Add(timer.Elapsed.TotalMilliseconds);
                Require(found.Item?.Occurrence.Report.ObservationRef == reference, "parent lookup");
            }
        });
        async Task Pace(double target)
        {
            var delay = TimeSpan.FromSeconds(target) - clock.Elapsed;
            if (!check && delay > TimeSpan.Zero) { await Task.Delay(delay, timeout.Token); }
        }
        int waits = 0, generated = 0;
        double blocked = 0;
        for (int tick = 0; tick < seconds * 5; tick++)
        {
            await Pace(tick / 5d);
            for (int j = 0; j < 60; j++)
            {
                var input = Generate(random, tick, j);
                var write = channel.Writer.WriteAsync(new(input, time.GetUtcNow()), timeout.Token);
                generated++;
                if (!write.IsCompletedSuccessfully)
                {
                    waits++;
                    var stamp = Stopwatch.GetTimestamp();
                    await write;
                    blocked += Stopwatch.GetElapsedTime(stamp).TotalMilliseconds;
                }
            }
        }
        await Pace(seconds);
        var elapsed = clock.Elapsed.TotalSeconds;
        channel.Writer.Complete();
        await worker;
        if (check)
        {
            Require(!processor.Process(new IncomingReport("lab.a", null, "lab.a.x0", 2, JsonElement.Parse("{}"))).Accepted, "invalid accepted");
            generated++;
        }
        await recorder.CompleteAsync(timeout.Token);
        await reads;
        var status = recorder.Status;
        long retained = Scalar("SELECT count(*) FROM reports");
        long children = Scalar("SELECT count(*) FROM signals");
        long bytes = Scalar("PRAGMA page_count") * Scalar("PRAGMA page_size");
        long reusable = Scalar("PRAGMA freelist_count") * Scalar("PRAGMA page_size");
        long walBytes = new FileInfo(path + "-wal").Length;
        long indexes = IndexSize(db, path);
        double projectedGiB = bytes * 1080000d / retained / (1L << 30);
        static double P95(List<double> values) => values.Count == 0 ? -1 : values.Order().ElementAt((int)Math.Ceiling(.95 * values.Count) - 1);
        var p95 = new { commit = P95(meter.Commits), current = P95(current), raw = P95(raw), parent = P95(parent) };
        string result = JsonSerializer.Serialize(new
        {
            capacity,
            Seed = seed,
            Catalog.Revision,
            seconds,
            elapsed,
            generated,
            offered = seconds * 300 / elapsed,
            admitted = processor.Counters.Accepted / elapsed,
            processor.Counters,
            status,
            waits,
            blocked,
            retained,
            children,
            meter.Present,
            meter.Absent,
            bytes,
            indexes,
            reusable,
            wal = walBytes,
            projectedGiB,
            projectedOneHourGiB = projectedGiB,
            ingressLost = channel.Lost,
            p95,
            current,
            raw,
            parent,
            samples,
            commitMs = meter.Commits
        });
        output ??= Path.Combine("artifacts", "history-load", seconds switch
        {
            3 => "check.json",
            20 => "probe.json",
            _ => "sustained.json"
        });
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(output))!);
        await File.WriteAllTextAsync(output, result);
        Console.WriteLine($"Results in {output}");

        int expected = seconds * 300;
        Require(generated == expected + (check ? 1 : 0) && processor.Counters.Rejected == (check ? 1 : 0)
            && processor.Counters.Accepted == expected && channel.Lost == 0, "admission counts");
        Require(status.Accepted == expected && status.Queued == expected && status.Committed == expected
            && status.Lost == 0 && status.Unresolved == 0 && retained == expected, $"Expected {expected} commits, retained {retained}, lost {status.Lost}");
        Require(children == seconds * 10000 && meter.Present == seconds * 7500
            && meter.Absent == seconds * 2500, "signal counts");
        await store.RecordLifecycleAsync(new("load", RecorderEvent.Stopped, DateTimeOffset.UtcNow), timeout.Token);
        db.Close();
        if (check)
        {
            await CheckRestart(path, live, status.Position!);
            await CheckSaturation(store, timeout.Token);
        }
        else
        {
            Require(processor.Counters.Accepted / elapsed >= 297, "Admitted fewer than 297 reports/s");
            Require(raw.Count > 0 && p95.commit < 2000 && p95.current < 100 &&
                p95.raw < 500 && p95.parent < 200 && projectedGiB <= 10, $"Gate miss: p95 ms {p95}, one-hour GiB {projectedGiB:F2}");
        }
    }
}
