using System.Text.Json;
using BenchmarkDotNet.Attributes;
using BenchmarkDotNet.Configs;
using BenchmarkDotNet.Jobs;
using BenchmarkDotNet.Running;
using BenchmarkDotNet.Toolchains.InProcess.Emit;
using Moav.Application;
using Moav.Application.Catalog;
using Moav.Application.Ingestion;
using Moav.Application.Live;
using Moav.Contracts.Observations;
using Moav.Contracts.Serialization;
using Moav.Contracts.Subscriptions;
using Moav.Provider.Abstractions;
using Moav.Provider.Benchmark;

namespace Moav.Load;

/// <summary>Extraction and serialization hot paths with the benchmark catalog's two report shapes.</summary>
[MemoryDiagnoser]
public class HotPaths
{
    private IngestionProcessor processor = null!;
    private IncomingReport fast = null!;
    private IncomingReport slow = null!;
    private SignalBatch batch = null!;
    private byte[] wire = [];
    private long sequence;

    [GlobalSetup]
    public async Task SetupAsync()
    {
        await using var provider = new BenchmarkProvider();
        var catalog = CatalogCompiler.Compile(await provider.LoadCatalogAsync(default), "benchmark");
        var options = new IngestionOptions();
        var live = new LiveState(catalog, TimeProvider.System, options);
        processor = new IngestionProcessor(catalog, live, TimeProvider.System, options, new(16), "bench");
        fast = Report("bench.fast-00", 25);
        slow = Report("bench.slow-00", 25);
        var now = DateTimeOffset.UtcNow;
        var value = JsonSerializer.SerializeToElement(42);
        batch = new("bench", 1, "sub", 1, 1, [.. Enumerable.Range(0, 500).Select(i => new SignalObservation("demo.benchmark", "bench-1",
            $"bench.fast-{i / 25:D2}.s{i % 25:D2}", $"bench.fast-{i / 25:D2}", "ref", "benchmark-r1", "bench", i, now, now, now, value,
            Contracts.Quality.Availability.Present, Contracts.Quality.Validity.Valid, Contracts.Quality.ObservationFlags.None))]);
        wire = JsonSerializer.SerializeToUtf8Bytes(batch, MoavJson.Options);
    }

    [Benchmark(Description = "Validate, extract and publish a 25-signal report")]
    public bool ExtractFast() => processor.Process(Next(fast)).Accepted;

    [Benchmark(Description = "Validate, extract and publish a 75-signal report with 25 present")]
    public bool ExtractSlow() => processor.Process(Next(slow)).Accepted;

    [Benchmark(Description = "Serialize a 500-observation SignalBatch")]
    public int SerializeBatch() => JsonSerializer.SerializeToUtf8Bytes(batch, MoavJson.Options).Length;

    [Benchmark(Description = "Deserialize a 500-observation SignalBatch")]
    public int DeserializeBatch() => JsonSerializer.Deserialize<SignalBatch>(wire, MoavJson.Options)!.Observations.Count;

    public static int Run(string[] args)
    {
        var config = ManualConfig.Create(DefaultConfig.Instance)
            .AddJob(Job.Default.WithToolchain(InProcessEmitToolchain.Instance))
            .WithArtifactsPath(Path.Combine("artifacts", "load", "microbench"));
        var summary = BenchmarkRunner.Run<HotPaths>(config, args);
        return summary.HasCriticalValidationErrors || summary.Reports.Any(r => !r.Success) ? 1 : 0;
    }

    // A new identity each time, so the duplicate window never short-circuits the work measured.
    private IncomingReport Next(IncomingReport template) => new(template.ProviderId, template.EntityId, template.ReportId,
        template.SchemaVersion, template.Data, template.SourceTimestamp, template.SourceSessionId,
        (++sequence).ToString(System.Globalization.CultureInfo.InvariantCulture));

    private static IncomingReport Report(string id, int present) => new("demo.benchmark", "bench-1", id, 1,
        JsonSerializer.SerializeToElement(Enumerable.Range(0, present).ToDictionary(i => $"s{i:D2}", i => i)),
        DateTimeOffset.UtcNow, "bench", "0");
}
