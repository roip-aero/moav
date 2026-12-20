using System.Text.Json;
using Microsoft.Extensions.Time.Testing;
using Moav.Application.Catalog;
using Moav.Application.Ingestion;
using Moav.Application.Live;
using Moav.Contracts.Serialization;
using Moav.Provider.Abstractions;

namespace Moav.Application.Tests;

/// <summary>Shared a.overview fixture and a fully wired processor with manually controlled time.</summary>
internal sealed class TestFixture
{
    public static readonly DateTimeOffset Start = new(2026, 1, 1, 10, 0, 0, TimeSpan.Zero);
    private static readonly string Root = Path.Combine(AppContext.BaseDirectory, "fixtures", "a-overview");

    public TestFixture(IngestionOptions? options = null)
    {
        Options = options ?? new IngestionOptions();
        Catalog = CatalogCompiler.Compile(LoadCatalog(), "example.adapter");
        Live = new LiveState(Catalog, Time, Options);
        Diagnostics = new IngestionDiagnostics(Options.DiagnosticCapacity);
        Processor = new IngestionProcessor(Catalog, Live, Time, Options, Diagnostics, "gw-test");
    }

    public FakeTimeProvider Time { get; } = new(Start);

    public IngestionOptions Options { get; }

    public CompiledCatalog Catalog { get; }

    public LiveState Live { get; }

    public IngestionDiagnostics Diagnostics { get; }

    public IngestionProcessor Processor { get; }

    public static string ProviderId => "demo.uav-a";

    public static ProviderCatalog LoadCatalog() =>
        JsonSerializer.Deserialize<ProviderCatalog>(File.ReadAllText(Path.Combine(Root, "catalog.json")), MoavJson.Options)!;

    public static IncomingReport Report(string name) =>
        JsonSerializer.Deserialize<IncomingReport>(File.ReadAllText(Path.Combine(Root, "reports", name + ".json")), MoavJson.Options)!;

    public static JsonDocument Expected() => JsonDocument.Parse(File.ReadAllText(Path.Combine(Root, "expected", "extractions.json")));

    public static IEnumerable<string> ReportNames(string prefix) =>
        Directory.EnumerateFiles(Path.Combine(Root, "reports"), prefix + "*.json").Select(Path.GetFileNameWithoutExtension).OfType<string>().Order(StringComparer.Ordinal);

    /// <summary>Builds a valid report for <paramref name="entityId"/> with the given level and source time.</summary>
    public static IncomingReport Make(string entityId, int level, DateTimeOffset? sourceTime, string? observationId = null, string session = "run-1", double? x = 1.0)
    {
        var xJson = x is { } value ? value.ToString(System.Globalization.CultureInfo.InvariantCulture) : "null";
        using var doc = JsonDocument.Parse($$$"""{"sampleLevel":{{{level}}},"available":true,"phase":"survey","readings":{"x":{{{xJson}}}}}""");
        return new IncomingReport(ProviderId, entityId, "a.overview", 1, doc.RootElement, sourceTime, session, observationId);
    }
}
