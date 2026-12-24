using System.IO.Compression;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;
using Microsoft.VisualBasic.FileIO;
using Moav.Application.History.Contracts;
using Moav.Application.History.Models;
using Moav.Contracts.Catalog;
using Moav.Gateway.Tests.History.Api;

namespace Moav.Gateway.Tests.History.Export;

public sealed class ExportTests : IDisposable
{
    private readonly DirectoryInfo directory = Directory.CreateTempSubdirectory();
    private static CancellationToken Token => TestContext.Current.CancellationToken;
    private static readonly Uri Route = new("/api/v1/history/export", UriKind.Relative);
    private ScriptedGatewayFactory Open(bool enabled = true) => new(new(Fixtures.Catalog()), new()
    {
        ["History:Enabled"] = enabled ? "true" : "false",
        ["History:Path"] = Path.Combine(directory.FullName, "export.sqlite")
    })
    { Clock = new FakeTimeProvider(DateTimeOffset.UnixEpoch.AddSeconds(10)) };

    public void Dispose() => directory.Delete(true);

    private static JsonNode Query(string format)
    {
        var query = JsonNode.Parse("""
        {"streams":[{"providerId":"test.one","entityId":"a","signalId":"test.number"}],
         "from":"1970-01-01T00:00:00Z","to":"1970-01-01T00:00:10Z","timeBasis":"received"}
        """)!.AsObject();
        query["format"] = format;
        return query;
    }

    [Fact]
    public async Task Disabled()
    {
        await using var host = Open(false);
        await host.WaitUntilReadyAsync();
        using var client = host.CreateClient();
        using var response = await client.PostAsJsonAsync(Route, Query("csv"), Token);
        Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
        Assert.Contains("HISTORY_DISABLED", await response.Content.ReadAsStringAsync(Token), StringComparison.Ordinal);
    }

    private const string SecondSchema = """{"type":"object","properties":{"n":{"type":["string","null"]},"extra":{"type":"boolean"}}}""";

    private static async Task<IHistoryStore> SeedAsync(ScriptedGatewayFactory host)
    {
        await host.WaitUntilReadyAsync();
        var store = host.Services.GetRequiredService<IHistoryStore>();
        await store.SaveCatalogAsync(HistoryApiTests.Catalog("r1"), Token);
        var second = HistoryApiTests.Catalog("r2");
        await store.SaveCatalogAsync(second with
        {
            Reports = [.. second.Reports.Select(r => r with { SchemaVersion = 2 })],
            Schemas = [new("test.schema", 2, JsonElement.Parse(SecondSchema))]
        }, Token);
        await store.WriteBatchAsync([.. HistoryApiTests.Golden().Select(item => item.Report.CatalogRevision == "r2"
            ? new AcceptedOccurrence(item.Report with { SchemaVersion = 2 }, item.Signals)
            : item)], Token);
        return store;
    }

    [Fact]
    public async Task CsvPreservesRepeatedValuesAndAvailability()
    {
        await using var host = Open();
        await SeedAsync(host);
        using var client = host.CreateClient();
        using var response = await client.PostAsJsonAsync(Route, Query("csv"), Token);
        response.EnsureSuccessStatusCode();
        Assert.Equal("text/csv", response.Content.Headers.ContentType!.MediaType);
        Assert.Equal("history.csv", response.Content.Headers.ContentDisposition!.FileName);
        using var parser = new TextFieldParser(await response.Content.ReadAsStreamAsync(Token));
        parser.SetDelimiters(",");
        var header = parser.ReadFields()!;
        var rows = new List<Dictionary<string, string>>();
        while (!parser.EndOfData)
        {
            var fields = parser.ReadFields()!;
            Assert.Equal(header.Length, fields.Length);
            rows.Add(header.Zip(fields).ToDictionary());
        }
        Assert.Equal(["ref-1", "ref-4", "ref-5", "ref-6", "ref-7"], rows.Select(r => r["observationRef"]));
        Assert.Equal(["present", "present", "present", "null", "absent"], rows.Select(r => r["availability"]));
        Assert.All(rows, row =>
        {
            Assert.Equal("test.one", row["providerId"]);
            Assert.Equal("a", row["entityId"]);
            Assert.Equal("test.number", row["signalId"]);
            Assert.Equal("test.packet", row["reportId"]);
            Assert.Equal("valid", row["validity"]);
            Assert.Equal("false", row["usedReceiptFallback"]);
            Assert.Equal(row["receivedTimestamp"], row["timestamp"]);
        });
        Assert.Equal(["gateway", "gateway", "gateway", "restart", "restart"], rows.Select(r => r["gatewaySessionId"]));
        Assert.Equal(["1", "4", "5", "1", "2"], rows.Select(r => r["ingestionSequence"]));
        Assert.Equal(["r1", "r1", "r1", "r2", "r2"], rows.Select(r => r["catalogRevision"]));
        Assert.Equal(["[]", "[]", "[\"duplicate\"]", "[\"outOfOrder\"]", "[\"sourceTimeUnavailable\"]"], rows.Select(r => r["flags"]));
        static string At(string seconds) => $"1970-01-01T00:00:{seconds}.0000000Z";
        Assert.Equal([At("01"), At("04"), At("05"), At("06"), At("07")], rows.Select(r => r["receivedTimestamp"]));
        Assert.Equal([At("02"), At("03"), At("03"), At("01"), At("07")], rows.Select(r => r["effectiveTimestamp"]));
        Assert.Equal([At("02"), At("03"), At("03"), At("01"), ""], rows.Select(r => r["sourceTimestamp"]));
        Assert.All(rows.Take(3), r => Assert.Equal("18446744073709551615", r["value"]));
        Assert.Equal("null", rows[3]["value"]);
        Assert.Equal("", rows[4]["value"]);
    }

    [Fact]
    public async Task BundleCarriesOriginalSchemasAndPartialCoverage()
    {
        await using var host = Open();
        var store = await SeedAsync(host);
        await store.ApplyRetentionAsync(new(DateTimeOffset.UnixEpoch.AddSeconds(2), UnderPressure: true), Token);
        using var client = host.CreateClient();
        var start = DateTimeOffset.UnixEpoch.AddSeconds(4);
        await store.RecordLossAsync(new(new(start, start.AddSeconds(1)), "overflow", false, 123, "test.two"), Token);
        var query = Query("zip");
        query["excludedFlags"] = new JsonArray("duplicate");
        using var response = await client.PostAsJsonAsync(Route, query, Token);
        response.EnsureSuccessStatusCode();
        Assert.Equal("application/zip", response.Content.Headers.ContentType!.MediaType);
        Assert.Equal("history.zip", response.Content.Headers.ContentDisposition!.FileName);
        using var archive = new ZipArchive(await response.Content.ReadAsStreamAsync(Token));
        string Read(string name)
        {
            using var reader = new StreamReader(archive.GetEntry(name)!.Open());
            return reader.ReadToEnd();
        }
        var manifest = JsonNode.Parse(Read("manifest.json"))!;
        Assert.DoesNotContain("test.two", Read("manifest.json"), StringComparison.Ordinal);
        Assert.NotNull(manifest["coverageScope"]);
        Assert.True(manifest["complete"]!.GetValue<bool>());
        Assert.Equal("1.0", manifest["formatVersion"]!.ToString());
        Assert.Contains("unselected", manifest["parentContext"]!.ToString(), StringComparison.Ordinal);
        Assert.Equal("partial", manifest["metadata"]!["receiptCoverage"]!["status"]!.ToString());
        foreach (var field in query.AsObject())
        {
            Assert.True(JsonNode.DeepEquals(field.Value, manifest["selection"]![field.Key]));
        }
        var catalogs = JsonNode.Parse(Read("catalog.json"))!.AsArray();
        Assert.Equal(["r1", "r2"], catalogs.Select(c => c!["revision"]!.ToString()));
        Assert.Equal(["r1", "r2"], manifest["revisions"]!.AsArray().Select(r => r!.ToString()));
        foreach (var catalog in catalogs)
        {
            var report = Assert.Single(catalog!["reports"]!.AsArray())!;
            var schema = Assert.Single(manifest["schemas"]!.AsArray(), s => s!["revision"]!.ToString() == catalog["revision"]!.ToString())!;
            Assert.Equal(report["schemaId"]!.ToString(), schema["schemaId"]!.ToString());
            Assert.Equal(report["schemaVersion"]!.ToString(), schema["version"]!.ToString());
            Assert.Equal("test.one", Assert.Single(catalog["sources"]!.AsArray())!["providerId"]!.ToString());
            Assert.Equal("a", Assert.Single(catalog["entities"]!.AsArray())!["id"]!.ToString());
            Assert.Equal("test.number", Assert.Single(catalog["signals"]!.AsArray())!["id"]!.ToString());
            var original = catalog["revision"]!.ToString() == "r1" ? HistoryApiTests.Catalog("r1").Schemas![0].Schema.GetRawText() : SecondSchema;
            var path = schema["path"]!.ToString();
            Assert.StartsWith("schemas/", path, StringComparison.Ordinal);
            Assert.True(JsonNode.DeepEquals(JsonNode.Parse(original), JsonNode.Parse(Read(path))));
        }
        foreach (var entry in new[] { "reports.ndjson", "signals.ndjson" })
        {
            var rows = Read(entry).Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(line => JsonNode.Parse(line)!).ToArray();
            Assert.Equal(["ref-4", "ref-6", "ref-7"], rows.Select(row => row["observationRef"]!.ToString()));
            Assert.Equal(["r1", "r2", "r2"], rows.Select(row => row["catalogRevision"]!.ToString()));
            if (entry == "reports.ndjson")
            {
                Assert.Equal(["1", "2", "2"], rows.Select(row => row["schemaVersion"]!.ToString()));
            }
        }
    }


    [Theory]
    [InlineData(LogicalValueType.Array, "[1]")]
    [InlineData(LogicalValueType.Object, "{}")]
    public async Task StructuredOrConflictingSelectionsFailBeforeAttachment(LogicalValueType type, string json)
    {
        await using var host = Open();
        await host.WaitUntilReadyAsync();
        var store = host.Services.GetRequiredService<IHistoryStore>();
        var catalog = HistoryApiTests.Catalog("r1");
        await store.SaveCatalogAsync(catalog with { Signals = [catalog.Signals[0] with { ValueType = type }] }, Token);
        var sample = HistoryApiTests.Sample(1);
        var data = JsonElement.Parse("{\"n\":" + json + "}");
        await store.WriteBatchAsync([new(sample.Report with { Data = data }, [sample.Signals[0] with { Value = data.GetProperty("n") }])], Token);
        using var client = host.CreateClient();
        var invalid = Query("zip");
        invalid["requiredFlags"] = new JsonArray("duplicate");
        invalid["excludedFlags"] = new JsonArray("duplicate");
        foreach (var request in new[] { Query("csv"), invalid })
        {
            using var response = await client.PostAsJsonAsync(Route, request, Token);
            Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
            Assert.Null(response.Content.Headers.ContentDisposition);
            Assert.Equal("application/problem+json", response.Content.Headers.ContentType!.MediaType);
        }
    }

    [Fact]
    public async Task EscapedTextAndDecimalRemainExactAndSharedParentAppearsOnce()
    {
        await using var host = Open();
        await host.WaitUntilReadyAsync();
        var store = host.Services.GetRequiredService<IHistoryStore>();
        var catalog = HistoryApiTests.Catalog("r1");
        var number = catalog.Signals[0] with { ValueType = LogicalValueType.Decimal };
        var text = number with { Id = "test.text", ValueType = LogicalValueType.String, ValuePath = "/text" };
        await store.SaveCatalogAsync(catalog with { Signals = [number, text] }, Token);
        var sample = HistoryApiTests.Sample(1);
        const string message = "one,\"two\"\r\nthree";
        const string exact = "9007199254740993.000000000001";
        var data = JsonSerializer.SerializeToElement(new { n = exact, text = message });
        await store.WriteBatchAsync([new(sample.Report with {Data=data},[
            sample.Signals[0] with {Value=data.GetProperty("n")},
            sample.Signals[0] with {SignalId="test.text",Value=data.GetProperty("text")}])], Token);
        using var client = host.CreateClient();
        var query = Query("csv");
        var key = query["streams"]![0]!.DeepClone();
        key["signalId"] = "test.text";
        query["streams"]!.AsArray().Add(key);
        using var csv = await client.PostAsJsonAsync(Route, query, Token);
        using var parser = new TextFieldParser(await csv.Content.ReadAsStreamAsync(Token));
        parser.SetDelimiters(",");
        var index = Array.IndexOf(parser.ReadFields()!, "value");
        Assert.Equal(exact, parser.ReadFields()![index]);
        Assert.Equal(message, parser.ReadFields()![index]);
        Assert.True(parser.EndOfData);
        query["format"] = "zip";
        using var zip = await client.PostAsJsonAsync(Route, query, Token);
        using var archive = new ZipArchive(await zip.Content.ReadAsStreamAsync(Token));
        using var reader = new StreamReader(archive.GetEntry("reports.ndjson")!.Open());
        Assert.Equal(message, JsonNode.Parse(reader.ReadLine()!)!["data"]!["text"]!.GetValue<string>());
        Assert.Null(reader.ReadLine());
    }
}
