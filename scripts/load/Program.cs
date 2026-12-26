using System.Globalization;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text.Json;
using Moav.Load;

if (args is ["--gateway-child", ..])
{
    return GatewayHost.Run(args[1..]);
}

if (args is ["--microbench", ..])
{
    return HotPaths.Run(args[1..]);
}

// Smoke runs them first: a check that no longer fires on its defect fails the run before anything is measured.
if (args is ["--self-check"] || args.Contains("--smoke"))
{
    var broken = await SelfCheck.RunAsync();
    if (broken > 0 || args is ["--self-check"])
    {
        return broken > 0 ? 1 : 0;
    }
}

var mode = "benchmark";
var duration = TimeSpan.Zero;
var seed = 105;
var retention = 0;
string? output = null;
var seriesQuery = true;
var release = false;
var workRoot = Path.GetTempPath();
var prefill = 0;
const string Usage = """
    Usage: [--smoke | --duration hh:mm:ss [--release] | --microbench | --self-check]; no mode runs the benchmark.
      --seed n                  Seed for payload values and stream selections.
      --retention-minutes n     History retention of the measured gateway.
      --prefill-minutes n       Before each launch, write n minutes of the full supported workload (all report definitions,
                                not only the queried series) directly into its history, with retention running, so queries
                                are measured against a database at steady state. 60 writes about 1.1 million reports,
                                needs about 6 GiB under --work-dir and takes several minutes per launch.
      --without-series-query    Diagnostic: omit the one-hour series query.
      --output file             Result file.
      --work-dir directory      Where databases and gateway logs are written.
    """;
for (var i = 0; i < args.Length; i++)
{
    string Value() => ++i < args.Length ? args[i] : throw new ArgumentException($"{args[i - 1]} needs a value.");
    switch (args[i])
    {
        case "--smoke":
            mode = "smoke";
            break;
        case "--duration":
            mode = "endurance";
            duration = TimeSpan.Parse(Value(), CultureInfo.InvariantCulture);
            break;
        // Release evidence: any supported-workload loss or missed target fails the run.
        case "--release":
            release = true;
            break;
        // Diagnostic: separates the cost of the one-hour series query from the rest of the workload.
        case "--without-series-query":
            seriesQuery = false;
            break;
        case "--seed":
            seed = int.Parse(Value(), CultureInfo.InvariantCulture);
            break;
        case "--retention-minutes":
            retention = int.Parse(Value(), CultureInfo.InvariantCulture);
            break;
        case "--prefill-minutes":
            prefill = int.Parse(Value(), CultureInfo.InvariantCulture);
            break;
        case "--help":
            Console.WriteLine(Usage);
            return 0;
        case "--output":
            output = Value();
            break;
        case "--work-dir":
            workRoot = Value();
            break;
        default:
            Console.Error.WriteLine($"Unknown option {args[i]}.");
            Console.Error.WriteLine(Usage);
            return 2;
    }
}

if (mode == "endurance" && duration <= TimeSpan.Zero)
{
    Console.Error.WriteLine("--duration must be positive.");
    return 2;
}

if (release && mode != "endurance")
{
    Console.Error.WriteLine("--release needs --duration.");
    return 2;
}

var started = DateTimeOffset.UtcNow;
var work = Directory.CreateTempSubdirectoryIn(workRoot, "moav-load-");
output ??= Path.Combine("artifacts", "load", $"{mode}-{started:yyyyMMdd'T'HHmmss'Z'}.json");
using var cancel = new CancellationTokenSource();
Console.CancelKeyPress += (_, e) =>
{
    e.Cancel = true;
    cancel.Cancel();
};
var launches = new List<Launch>();
object? endurance = null;
string? fatal = null;
try
{
    var durations = mode switch
    {
        // Each measured phase outlasts the longest stall limit, so a stream that dies early in it is seen.
        "smoke" => new PhaseDurations(Seconds(6), Seconds(2), Seconds(6), TimeSpan.Zero, TimeSpan.FromMinutes(1)),
        "endurance" => new PhaseDurations(duration, TimeSpan.Zero, TimeSpan.Zero, TimeSpan.Zero, TimeSpan.FromHours(1)),
        _ => new PhaseDurations(Seconds(90), Seconds(20), Seconds(30), Seconds(20), TimeSpan.FromHours(1)),
    };
    var options = new Options(work, seed, durations, seriesQuery, release, TimeSpan.FromMinutes(prefill));
    if (mode == "endurance")
    {
        endurance = await Scenarios.EnduranceAsync(options, retention == 0 ? 60 : retention, launches, cancel.Token);
    }
    else
    {
        await Scenarios.MatrixAsync(options, mode == "smoke", retention == 0 ? 180 : retention, launches, cancel.Token);
    }
}
#pragma warning disable CA1031 // Whatever ends the run, its partial evidence is written and the exit code is nonzero.
catch (Exception error)
#pragma warning restore CA1031
{
    fatal = error.ToString();
    Console.Error.WriteLine(error);
}

var failures = launches.SelectMany(l => l.Failures.Concat(l.Phases.SelectMany(p => p.Failures.Select(f => $"{p.Name}: {f}")))
    .Select(f => $"{l.Profile}/{l.RateProfile}{(l.Export ? "/export" : "")}: {f}")).ToList();
if (fatal is not null)
{
    failures.Add("The run did not complete: " + fatal.Split('\n')[0].Trim());
}

if (release)
{
    Gates.Release(launches, failures);
}

if (mode == "smoke")
{
    Gates.Ceilings(launches, LossCeilings.Read(), failures);
}

var findings = launches.SelectMany(l => l.Findings.Select(f => $"{l.Profile}/{l.RateProfile}{(l.Export ? "/export" : "")}: {f}")).ToList();
var gatewayAssembly = GatewayHost.Assembly;
var drive = new DriveInfo(Path.GetPathRoot(Path.GetFullPath(work))!);
var report = new
{
    mode,
    release,
    status = failures.Count > 0 ? "failed" : findings.Count > 0 ? "passed-with-findings" : "passed",
    failures,
    findings,
    started,
    finished = DateTimeOffset.UtcNow,
    build = new
    {
        version = gatewayAssembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion,
        configuration = gatewayAssembly.GetCustomAttribute<AssemblyConfigurationAttribute>()?.Configuration,
        runtime = RuntimeInformation.FrameworkDescription,
    },
    machine = new
    {
        os = RuntimeInformation.OSDescription,
        architecture = RuntimeInformation.OSArchitecture.ToString(),
        processor = Machine.Processor(),
        logicalProcessors = Environment.ProcessorCount,
        memoryBytes = GC.GetGCMemoryInfo().TotalAvailableMemoryBytes,
        workDrive = new { drive.DriveFormat, drive.TotalSize, drive.AvailableFreeSpace },
        sharedWithOtherWork = "not controlled by the harness; clients, collector and gateway share this machine",
    },
    dataset = new { revision = "benchmark-r1", provider = "demo.benchmark", reportDefinitions = 100, signals = 5000 },
    seed,
    prefillMinutes = prefill,
    targetRates = new { sustainedReportsPerSecond = 300, sustainedObservationsPerSecond = 7500, peakReportsPerSecond = 1500, peakSeconds = 10 },
    sdk = new
    {
        package = "Moav.Client",
        interactive = new { clients = Consumers.InteractiveClients, streamsPerClient = Consumers.InteractiveStreams, delivery = "Latest (100 ms)" },
        backend = new
        {
            clients = Consumers.BackendClients,
            streamsPerClient = Consumers.BackendStreams,
            delivery = "500 streams each: EveryObservation, OnChange, Latest (100 ms), EveryObservation",
        },
    },
    concurrency = new { gatewayLogicalProcessors = GatewayProcess.Cores, gatewayHeapLimitBytes = GatewayProcess.HeapLimitBytes, historyQueryLoops = 1, seriesQuery },
    storage = new { engine = "SQLite WAL, synchronous=FULL", budgetBytes = 10L * 1024 * 1024 * 1024, note = "Per-launch settings are under launches[].settings." },
    percentileMethod = "Nearest rank over every value in 0.1 ms bins (upper bin edge); samples are every Nth raw value, N = sampleEvery.",
    notRun = Gates.NotRun(mode, fatal is null ? duration : TimeSpan.Zero),
    endurance,
    fatal,
    launches,
};
Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(output))!);
await File.WriteAllTextAsync(output, JsonSerializer.Serialize(report, new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase }));
Summary.Print(launches, failures, findings);
Console.WriteLine($"Results in {Path.GetFullPath(output)}");
try
{
    if (failures.Count == 0)
    {
        Directory.Delete(work, true);
    }
    else
    {
        foreach (var database in Directory.EnumerateFiles(work, "*.db*", SearchOption.AllDirectories))
        {
            File.Delete(database);
        }

        Console.WriteLine($"Gateway logs kept in {work}");
    }
}
catch (IOException error)
{
    Console.Error.WriteLine($"Could not remove {work}: {error.Message}");
}

return failures.Count == 0 ? 0 : 1;

static TimeSpan Seconds(int value) => TimeSpan.FromSeconds(value);

namespace Moav.Load
{
    internal static class Directories
    {
        extension(Directory)
        {
            public static string CreateTempSubdirectoryIn(string root, string prefix) =>
                Directory.CreateDirectory(Path.Combine(Path.GetFullPath(root), prefix + Guid.NewGuid().ToString("N")[..12])).FullName;
        }
    }
}
