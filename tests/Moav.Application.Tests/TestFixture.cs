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

    public TestFixture(IngestionOptions? options = null, ProviderCatalog? catalog = null)
    {
        Options = options ?? new IngestionOptions();
        Catalog = CatalogCompiler.Compile(catalog ?? LoadCatalog(), "example.adapter");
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

    /// <summary>
    /// The fixture catalog plus an optional measurement <c>a.reading-y</c> (<c>/readings/y</c>), an object signal
    /// <c>a.readings</c> (<c>/readings</c>) and a report
    /// <c>a.status</c> that declares no signals.
    /// </summary>
    public static ProviderCatalog ExtendedCatalog()
    {
        var c = LoadCatalog();
        var x = c.Signals.Single(s => s.Id == "a.reading-x");
        using var statusSchema = JsonDocument.Parse("""{"type":"object","properties":{"note":{"type":"string"}}}""");
        return c with
        {
            Reports = [.. c.Reports, c.Reports[0] with { Id = "a.status", DisplayName = "Status", SchemaId = "a.status" }],
            Signals =
            [
                .. c.Signals,
                x with { Id = "a.reading-y", ValuePath = "/readings/y", DisplayName = "Reading Y" },
                x with { Id = "a.readings", ValuePath = "/readings", DisplayName = "Readings", ValueType = Contracts.Catalog.LogicalValueType.Object },
            ],
            Schemas = [.. c.Schemas, new Contracts.Catalog.SchemaDescriptor("a.status", 1, statusSchema.RootElement)],
        };
    }

    public static IncomingReport Report(string name) =>
        JsonSerializer.Deserialize<IncomingReport>(File.ReadAllText(Path.Combine(Root, "reports", name + ".json")), MoavJson.Options)!;

    public static JsonDocument Expected() => JsonDocument.Parse(File.ReadAllText(Path.Combine(Root, "expected", "extractions.json")));

    public static IEnumerable<string> ReportNames(string prefix) =>
        Directory.EnumerateFiles(Path.Combine(Root, "reports"), prefix + "*.json").Select(Path.GetFileNameWithoutExtension).OfType<string>().Order(StringComparer.Ordinal);

    /// <summary>Builds a valid report for <paramref name="entityId"/> with the given level and source time.</summary>
    /// <remarks><paramref name="y"/> is omitted from the payload when null.</remarks>
    public static IncomingReport Make(string entityId, int level, DateTimeOffset? sourceTime, string? observationId = null, string session = "run-1", double? x = 1.0, double? y = null)
    {
        var xJson = x is { } value ? value.ToString(System.Globalization.CultureInfo.InvariantCulture) : "null";
        var yJson = y is { } yValue ? ",\"y\":" + yValue.ToString(System.Globalization.CultureInfo.InvariantCulture) : string.Empty;
        using var doc = JsonDocument.Parse($$$"""{"sampleLevel":{{{level}}},"available":true,"phase":"survey","readings":{"x":{{{xJson}}}{{{yJson}}}}}""");
        return new IncomingReport(ProviderId, entityId, "a.overview", 1, doc.RootElement, sourceTime, session, observationId);
    }
}
