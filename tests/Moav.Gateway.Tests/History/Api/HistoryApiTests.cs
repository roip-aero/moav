using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;
using Moav.Application.History.Contracts;
using Moav.Application.History.Models;
using Moav.Contracts.Catalog;
using Moav.Contracts.Observations;
using Moav.Contracts.Quality;

namespace Moav.Gateway.Tests.History.Api;

public sealed class HistoryApiTests
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;
    private static Uri Route(string path) => new("/api/v1/history/" + path, UriKind.Relative);

    [Theory]
    [InlineData("false", "HISTORY_DISABLED")]
    [InlineData("true", "HISTORY_UNAVAILABLE")]
    public async Task InactiveStorageReturnsProblem(string enabled, string code)
    {
        await using var host = new ScriptedGatewayFactory(new(Fixtures.Catalog()), new()
        {
            ["History:Enabled"] = enabled,
            ["History:Path"] = Path.TrimEndingDirectorySeparator(Path.GetTempPath())
        });
        await host.WaitUntilReadyAsync();
        using var client = host.CreateClient();
        using var response = await client.GetAsync(Route("availability"), Token);
        Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
        var problem = await response.Content.ReadFromJsonAsync<JsonObject>(Token);
        Assert.Equal(code, problem!["code"]!.ToString());
        Assert.NotNull(problem["traceId"]);
        host.Provider.Emit(Fixtures.Report("valid-unit-a-1"));
        await Eventually.TrueAsync(() => host.Runtime.Data!.Live.CommittedSequence == 1, "live delivery");
        using var current = await client.PostAsJsonAsync(new Uri("/api/v1/current/signals/query", UriKind.Relative),
            new { streams = new[] { new { providerId = "demo.uav-a", entityId = "unit-a", signalId = "a.reading-x" } } }, Token);
        current.EnsureSuccessStatusCode();
        Assert.NotNull((await current.Content.ReadFromJsonAsync<JsonNode>(Token))!["items"]![0]!["latest"]);
    }

    [Fact]
    public async Task ProbeOnlyHostDoesNotMapHistory()
    {
        await using var host = new ScriptedGatewayFactory(new(Fixtures.Catalog()), new() { ["Provider:Type"] = "None" });
        using var client = host.CreateClient();
        using var response = await client.GetAsync(Route("availability"), Token);
        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
    }

    private static readonly DateTimeOffset Start = DateTimeOffset.UnixEpoch;

    [Fact]
    public async Task AggregateHonorsRequestAbortAfterParameterBinding()
    {
        using var directory = new TempHistoryDirectory();
        var path = Path.Combine(directory.Path, "abort.sqlite");
        await using var factory = Open(path);
        await using var host = factory.WithWebHostBuilder(builder => builder.ConfigureTestServices(services =>
        {
            services.AddHttpContextAccessor();
            services.AddTransient<IHistoryStore>(provider =>
            {
                // Simulate a request deadline installed after the route arguments were bound.
                if (provider.GetRequiredService<IHttpContextAccessor>().HttpContext is { } context)
                {
                    context.RequestAborted = new CancellationToken(canceled: true);
                }
                return new Moav.Infrastructure.Sqlite.SqliteHistoryStore(path);
            });
        }));
        using var client = host.CreateClient();
        await Eventually.TrueAsync(async () =>
        {
            using var ready = await client.GetAsync(new Uri("/health/ready", UriKind.Relative), Token);
            return ready.IsSuccessStatusCode;
        }, "gateway readiness", ProviderGatewayFactory.StartupGuard);
        var query = JsonNode.Parse("""
            {"streams":[{"providerId":"test.one","entityId":"a","signalId":"test.number"}],
             "from":"1970-01-01T00:00:01Z","to":"1970-01-01T00:00:05Z","mode":"numericBuckets","bucketWidthMs":3000}
            """);
        using var response = await client.PostAsJsonAsync(Route("signals/query"), query, Token);
        Assert.Equal(StatusCodes.Status499ClientClosedRequest, (int)response.StatusCode);
    }

    [Fact]
    public async Task BucketsRetainOriginalParentsAndCoverage()
    {
        using var directory = new TempHistoryDirectory();
        await using var host = Open(Path.Combine(directory.Path, "aggregate.sqlite"));
        await host.WaitUntilReadyAsync();
        var store = host.Services.GetRequiredService<IHistoryStore>();
        await store.SaveCatalogAsync(Catalog("r1"), Token);
        await store.SaveCatalogAsync(Catalog("r2"), Token);
        string[] values = ["2", "10", "4"];
        var end = await store.WriteBatchAsync([.. values.Select((n, i) =>
            Occurrence(Sample(i + 1).Report with
            {
                CatalogRevision = i == 1 ? "r2" : "r1",
                Flags = i == 1 ? ObservationFlags.OutsideExpectedRange : ObservationFlags.None,
                ReceivedTimestamp = i == 1 ? Start.AddSeconds(5) : Start.AddSeconds(i + 1),
                Data = JsonSerializer.SerializeToElement(new { n })
            }))], Token);
        using var client = host.CreateClient();
        var query = JsonNode.Parse("""
            {"streams":[{"providerId":"test.one","entityId":"a","signalId":"test.number"}],
             "from":"1970-01-01T00:00:01Z","to":"1970-01-01T00:00:05Z","mode":"numericBuckets","bucketWidthMs":3000}
            """)!;
        var result = await PostAsync(client, "signals", query);
        Assert.Equal(end.Token, result["metadata"]!["committedPosition"]!["token"]!.ToString());
        Assert.NotNull(result["metadata"]!["receiptCoverage"]);
        var buckets = result["items"]![0]!["buckets"]!;
        var first = buckets[0]!;
        Assert.Equal("5.3333333333333333333333333333", first["average"]!.ToString());
        Assert.Equal(3, first["validCount"]!.GetValue<int>());
        foreach (var (field, index, value) in new[] { ("first", 1, "2"), ("minimum", 1, "2"), ("maximum", 2, "10"), ("last", 3, "4") })
        {
            var point = first[field]!;
            Assert.Equal(Start.AddSeconds(index), point["timestamp"]!.GetValue<DateTimeOffset>());
            var observation = point["observation"]!;
            Assert.Equal(value, observation["value"]!.ToString());
            var parent = await GetAsync(client, "reports/" + observation["observationRef"]);
            Assert.Equal(value, parent["item"]!["report"]!["data"]!["n"]!.ToString());
            Assert.Equal(index == 2 ? "r2" : "r1", parent["item"]!["report"]!["catalogRevision"]!.ToString());
            Assert.NotNull(parent["definition"]);
            Assert.NotNull(parent["schema"]);
        }
        Assert.Equal(Start.AddSeconds(5), buckets[1]!["to"]!.GetValue<DateTimeOffset>());
        Assert.Equal(0, buckets[1]!["totalCount"]!.GetValue<int>());
        Assert.Null(buckets[1]!["first"]);
        Assert.Null(buckets[1]!["average"]);
        query["limit"] = 2;
        Assert.True(JsonNode.DeepEquals(result, await PostAsync(client, "signals", query)));
        foreach (var (name, selection) in new (string, JsonNode)[] { ("excludedFlags", new JsonArray("outsideExpectedRange")), ("timeBasis", "received") })
        {
            var filtered = query.DeepClone();
            filtered[name] = selection;
            var reduced = (await PostAsync(client, "signals", filtered))["items"]![0]!["buckets"]![0]!;
            Assert.Equal("4", reduced["maximum"]!["observation"]!["value"]!.ToString());
            Assert.Equal("3", reduced["average"]!.ToString());
        }
        await store.WriteBatchAsync([Occurrence(Sample(4).Report with { Flags = ObservationFlags.Duplicate })], Token);
        var duplicate = (await PostAsync(client, "signals", query))["items"]![0]!["buckets"]![1]!;
        Assert.Equal(1, duplicate["qualityCounts"]!["duplicate"]!.GetValue<int>());
        Assert.Equal(0, duplicate["validCount"]!.GetValue<int>());
        query["qualityPolicy"] = "excludeDuplicates";
        Assert.Equal(0, (await PostAsync(client, "signals", query))["items"]![0]!["buckets"]![1]!["totalCount"]!.GetValue<int>());
        foreach (var (field, value) in new (string, JsonNode)[] { ("bucketWidthMs", 0), ("mode", "raw"), ("cursor", "opaque") })
        {
            var invalid = query.DeepClone();
            invalid[field] = value;
            var problem = await PostAsync(client, "signals", invalid, HttpStatusCode.BadRequest);
            Assert.NotNull(problem["errors"]![field == "mode" ? "bucketWidthMs" : field]);
        }
        query["mode"] = "stateTransitions";
        query.AsObject().Remove("bucketWidthMs");
        Assert.NotNull((await PostAsync(client, "signals", query, HttpStatusCode.BadRequest))["errors"]!["streams[0]"]);
    }

    private sealed class TempHistoryDirectory : IDisposable
    {
        private readonly DirectoryInfo directory = Directory.CreateTempSubdirectory();
        public string Path => directory.FullName;
        public void Dispose() => directory.Delete(true);
    }

    [Theory]
    [InlineData(LogicalValueType.Boolean, "true", "false")]
    [InlineData(LogicalValueType.Enum, "\"on\"", "\"off\"")]
    public async Task TransitionsRetainQualityAcrossPages(LogicalValueType type, string on, string off)
    {
        using var directory = new TempHistoryDirectory();
        await using var host = Open(Path.Combine(directory.Path, "states.sqlite"));
        await host.WaitUntilReadyAsync();
        var store = host.Services.GetRequiredService<IHistoryStore>();
        var catalog = Catalog("r1");
        await store.SaveCatalogAsync(catalog with
        {
            Signals = [catalog.Signals[0] with { ValueType = type, EnumValues = type == LogicalValueType.Enum ? ["on", "off"] : null }]
        }, Token);
        await store.WriteBatchAsync([.. Enumerable.Range(1, 4).Select(i => Occurrence(Sample(i).Report with
        {
            Data = JsonElement.Parse("{\"n\":" + (i == 4 ? off : on) + "}"),
            Flags = i == 4 ? ObservationFlags.OutOfOrder : ObservationFlags.None
        }))], Token);
        using var client = host.CreateClient();
        var result = await PostAsync(client, "signals", new
        {
            streams = new[] { new { providerId = "test.one", entityId = "a", signalId = "test.number" } },
            from = "1970-01-01T00:00:01Z",
            to = "1970-01-01T00:00:05Z",
            mode = "stateTransitions",
            limit = 2
        });
        var items = result["items"]![0]!["items"]!.AsArray();
        Assert.Equal(2, items.Count);
        Assert.Equal("ref-1", items[0]!["observation"]!["observationRef"]!.ToString());
        Assert.Equal(Start.AddSeconds(4), items[1]!["timestamp"]!.GetValue<DateTimeOffset>());
        Assert.Equal("outOfOrder", items[1]!["observation"]!["flags"]![0]!.ToString());
    }

    [Theory]
    [InlineData(LogicalValueType.String, "\"event\"")]
    [InlineData(LogicalValueType.Object, "{\"reading\":\"9007199254740993\"}")]
    [InlineData(LogicalValueType.Array, "[1,null,false]")]
    public async Task RawOnlyValuesRoundTripAndRejectAggregation(LogicalValueType type, string value)
    {
        using var directory = new TempHistoryDirectory();
        await using var host = Open(Path.Combine(directory.Path, "events.sqlite"));
        await host.WaitUntilReadyAsync();
        var store = host.Services.GetRequiredService<IHistoryStore>();
        var catalog = Catalog("r1");
        await store.SaveCatalogAsync(catalog with { Signals = [catalog.Signals[0] with { ValueType = type }] }, Token);
        await store.WriteBatchAsync([Occurrence(Sample(1).Report with { Data = JsonElement.Parse("{\"n\":" + value + "}") })], Token);
        using var client = host.CreateClient();
        var query = JsonNode.Parse("""
            {"streams":[{"providerId":"test.one","entityId":"a","signalId":"test.number"}],
             "from":"1970-01-01T00:00:00Z","to":"1970-01-01T00:00:02Z"}
            """)!;
        var result = await PostAsync(client, "signals", query);
        Assert.True(JsonNode.DeepEquals(JsonNode.Parse(value), result["items"]![0]!["items"]![0]!["observation"]!["value"]));
        query["mode"] = "stateTransitions";
        Assert.NotNull((await PostAsync(client, "signals", query, HttpStatusCode.BadRequest))["errors"]!["streams[0]"]);
        query["mode"] = "numericBuckets";
        query["bucketWidthMs"] = 1000;
        Assert.NotNull((await PostAsync(client, "signals", query, HttpStatusCode.BadRequest))["errors"]!["streams[0]"]);
    }

    internal static AcceptedOccurrence Sample(int index)
    {
        var time = Start.AddSeconds(index);
        var report = new ReportObservation("test.one", "a", "test.packet", "r1", 1, "run", $"id-{index}", "gateway",
            index, $"ref-{index}", time, time, JsonElement.Parse("""{"n":"18446744073709551615"}"""), Validity.Valid, ObservationFlags.None);
        return Occurrence(report);
    }

    private static AcceptedOccurrence Occurrence(ReportObservation report)
    {
        var present = report.Data.TryGetProperty("n", out var n);
        var availability = !present ? Availability.Absent : n.ValueKind == JsonValueKind.Null ? Availability.Null : Availability.Present;
        var signal = new SignalObservation(report.ProviderId, report.EntityId, "test.number", report.ReportId, report.ObservationRef,
            report.CatalogRevision, report.GatewaySessionId, report.IngestionSequence, report.SourceTimestamp, report.ReceivedTimestamp,
            report.SourceTimestamp ?? report.ReceivedTimestamp, present ? n : null, availability, report.Validity, report.Flags);
        return new(report, [signal], 7);
    }

    internal static IEnumerable<AcceptedOccurrence> Golden()
    {
        var path = Path.Combine(AppContext.BaseDirectory, "fixtures", "history", "accepted.json");
        var index = 0;
        foreach (var row in JsonElement.Parse(File.ReadAllText(path)).EnumerateArray())
        {
            var report = Sample(++index).Report with
            {
                ProviderId = row[0].GetString()!,
                EntityId = row[1].GetString(),
                CatalogRevision = row[2].GetString()!,
                ObservationId = row[3].GetString(),
                SourceTimestamp = row[4].ValueKind == JsonValueKind.Null ? null : Start.AddSeconds(row[4].GetInt32()),
                Flags = Enum.Parse<ObservationFlags>(row[5].GetString()!),
                Data = row[6],
                GatewaySessionId = index > 5 ? "restart" : "gateway",
                IngestionSequence = index > 5 ? index - 5 : index,
            };
            yield return Occurrence(report);
        }
    }

    internal static CatalogManifest Catalog(string revision)
    {
        string[] origins = ["test.one", "test.two"];
        return new("1.0", revision, "test.adapter",
            [.. origins.Select(p => new SourceDescriptor(p, p, revision, []))],
            [new("test.one", "a", "A"), new("test.one", "b", "B"), new("test.two", "a", "A")],
            [.. origins.Select(p => new ReportDescriptor(p, "test.packet", "Packet", "test.schema", 1, true, null, [], []))],
            [.. origins.Select(p => new SignalDescriptor(p, "test.number", "test.packet", "/n",
                p == "test.two" ? LogicalValueType.Decimal : LogicalValueType.UInt64,
                "Count", null, null, null, null, null, null, [], []))],
            [new("test.schema", 1, JsonElement.Parse("""{"type":"object","properties":{"n":{"type":["string","null"]}}}"""))]);
    }

    private static ScriptedGatewayFactory Open(string path, int batchSize = 100) => new(new(Fixtures.Catalog()), new()
    {
        ["History:Path"] = path,
        ["History:Enabled"] = "true",
        ["History:FlushIntervalMs"] = "60000",
        ["History:BatchSize"] = batchSize.ToString(System.Globalization.CultureInfo.InvariantCulture),
    })
    { Clock = new FakeTimeProvider(Start.AddSeconds(10)) };

    private static async Task<JsonNode> PostAsync(HttpClient client, string route, object body, HttpStatusCode status = HttpStatusCode.OK)
    {
        using var response = await client.PostAsJsonAsync(Route(route + "/query"), body, Token);
        Assert.Equal(status, response.StatusCode);
        return (await response.Content.ReadFromJsonAsync<JsonNode>(Token))!;
    }

    [Fact]
    public async Task RawQueriesPreserveOriginalStreamsClocksAndValues()
    {
        var directory = Directory.CreateTempSubdirectory();
        try
        {
            await using var host = Open(Path.Combine(directory.FullName, "raw.sqlite"));
            await host.WaitUntilReadyAsync();
            var store = host.Services.GetRequiredService<IHistoryStore>();
            await store.SaveCatalogAsync(Catalog("r1"), Token);
            await store.SaveCatalogAsync(Catalog("r2"), Token);
            var position = await store.WriteBatchAsync([.. Golden()], Token);
            await store.RecordLossAsync(new(new(Start.AddSeconds(4), Start.AddSeconds(5)), "overflow", false, 2), Token);
            using var client = host.CreateClient();
            var fixture = JsonNode.Parse(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "fixtures", "history-api", "raw.json")))!;
            var query = fixture["query"]!;
            var result = await PostAsync(client, "signals", query);
            var expected = JsonNode.Parse(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "fixtures", "history-api", "response.json")));
            Assert.True(JsonNode.DeepEquals(expected, JsonNode.Parse(result.ToJsonString().Replace(position.Lineage, "example", StringComparison.Ordinal))));
            var series = result["items"]!;
            Assert.Equal(position.Lineage, result["metadata"]!["committedPosition"]!["lineage"]!.ToString());
            var metadata = result["metadata"]!;
            Assert.Equal("1970-01-01T00:00:01.0000000Z", metadata["available"]!["from"]!.ToString());
            Assert.Equal("partial", metadata["receiptCoverage"]!["status"]!.ToString());
            Assert.Equal("overflow", metadata["receiptCoverage"]!["gaps"]![0]!["reason"]!.ToString());
            Assert.True(JsonNode.DeepEquals(metadata,
                await GetAsync(client, "availability?from=1970-01-01T00:00:02Z&to=1970-01-01T00:00:08Z")));
            Assert.Equal(1, result["missingSourceCount"]!.GetValue<int>());
            Assert.Equal("r2", series[0]!["previous"]!["observation"]!["catalogRevision"]!.ToString());
            Assert.Equal("0", series[1]!["items"]![0]!["observation"]!["value"]!.ToString());
            Assert.Equal("9007199254740993.000000000001", series[2]!["items"]![0]!["observation"]!["value"]!.ToString());
            fixture["first"]!["position"]!["lineage"] = position.Lineage;
            Assert.True(JsonNode.DeepEquals(fixture["first"], series[0]!["items"]![0]));
            foreach (var clock in new[] { "source", "received", "effective" })
            {
                query["timeBasis"] = clock;
                var page = await PostAsync(client, "signals", query);
                var items = page["items"]![0]!["items"]!.AsArray();
                Assert.Equal(fixture[clock]!.AsArray().Select(i => i!.ToString()), items.Select(i => i!["observation"]!["observationRef"]!.ToString()));
                Assert.Equal(clock == "effective", items.Last()!["usedReceiptFallback"]!.GetValue<bool>());
            }
            query["requiredFlags"] = new JsonArray("duplicate");
            query["excludedFlags"] = new JsonArray("outOfOrder");
            var filtered = await PostAsync(client, "signals", query);
            Assert.Equal("ref-5", Assert.Single(filtered["items"]![0]!["items"]!.AsArray())!["observation"]!["observationRef"]!.ToString());
            query["qualityPolicy"] = "excludeDuplicates";
            await PostAsync(client, "signals", query, HttpStatusCode.BadRequest);
            query["requiredFlags"] = new JsonArray();
            Assert.Equal(3, (await PostAsync(client, "signals", query))["items"]![0]!["items"]!.AsArray().Count);
            query["qualityPolicy"] = "validMeasurements";
            Assert.Equal(2, (await PostAsync(client, "signals", query))["items"]![0]!["items"]!.AsArray().Count);
            query["streams"] = JsonNode.Parse("""[{"providerId":"test.one","entityId":"a","reportId":"test.packet"}]""");
            query["to"] = "1970-01-01T00:00:03Z";
            var reports = await PostAsync(client, "reports", query);
            Assert.Equal("ref-1", Assert.Single(reports["items"]![0]!["items"]!.AsArray())!["observation"]!["observationRef"]!.ToString());
            var duplicate = query.DeepClone();
            duplicate["streams"]!.AsArray().Add(query["streams"]![0]!.DeepClone());
            Assert.Equal("VALIDATION_FAILED", (await PostAsync(client, "reports", duplicate, HttpStatusCode.BadRequest))["code"]!.ToString());
            foreach (var (name, value) in new (string, JsonNode)[] { ("mode", "average"), ("flags", "invalid"), ("limit", 10001),
                ("from", "1970-01-01T00:00:03Z"), ("from", "1970-01-01T00:00:02+01:00"), ("limit", 0), ("requiredFlags", new JsonArray("unknown")) })
            {
                var invalid = query.DeepClone();
                invalid[name] = value;
                var problem = await PostAsync(client, "reports", invalid, HttpStatusCode.BadRequest);
                Assert.Equal("VALIDATION_FAILED", problem["code"]!.ToString());
            }
        }
        finally
        {
            directory.Delete(true);
        }
    }

    [Fact]
    public async Task CursorPinsBoundaryAndDistinguishesInvalidForeignTrimmedAndExpired()
    {
        var directory = Directory.CreateTempSubdirectory();
        try
        {
            await using var host = Open(Path.Combine(directory.FullName, "pages.sqlite"));
            await host.WaitUntilReadyAsync();
            using var client = host.CreateClient();
            var store = host.Services.GetRequiredService<IHistoryStore>();
            await store.SaveCatalogAsync(Catalog("r1"), Token);
            var end = await store.WriteBatchAsync([Sample(1), Sample(2), Sample(3)], Token);
            var query = JsonNode.Parse("""
                {"streams":[{"providerId":"test.one","entityId":"a","reportId":"test.packet"}],
                 "from":"1970-01-01T00:00:01Z","to":"1970-01-01T00:00:03Z","limit":1}
                """)!;
            var first = await PostAsync(client, "reports", query);
            var cursor = first["nextCursor"]!.ToString();
            query["cursor"] = cursor + "A";
            Assert.Equal("CURSOR_INVALID", (await PostAsync(client, "reports", query, HttpStatusCode.BadRequest))["code"]!.ToString());
            query["cursor"] = cursor;
            query["timeBasis"] = "received";
            Assert.Equal("CURSOR_INVALID", (await PostAsync(client, "reports", query, HttpStatusCode.BadRequest))["code"]!.ToString());
            query["timeBasis"] = "source";
            query["from"] = "1970-01-01T00:00:01.0000000Z";
            await store.WriteBatchAsync([Occurrence(Sample(4).Report with { SourceTimestamp = Start.AddSeconds(1).AddTicks(1) })], Token);
            var last = await PostAsync(client, "reports", query);
            Assert.True(JsonNode.DeepEquals(first["metadata"], last["metadata"]));
            Assert.Equal(end.Token, last["metadata"]!["committedPosition"]!["token"]!.ToString());
            Assert.Equal("ref-2", Assert.Single(last["items"]![0]!["items"]!.AsArray())!["observation"]!["observationRef"]!.ToString());
            Assert.False(last["hasMore"]!.GetValue<bool>());
            var fractional = query.DeepClone();
            fractional["cursor"] = null;
            fractional["from"] = "1970-01-01T00:00:01.0000001Z";
            fractional["to"] = "1970-01-01T00:00:02.0000000Z";
            var narrow = await PostAsync(client, "reports", fractional);
            Assert.Equal("1970-01-01T00:00:01.0000001Z", Assert.Single(narrow["items"]![0]!["items"]!.AsArray())!["timestamp"]!.ToString());
            Assert.False(narrow["hasMore"]!.GetValue<bool>());
            await using var other = Open(Path.Combine(directory.FullName, "foreign.sqlite"));
            await other.WaitUntilReadyAsync();
            using var foreign = other.CreateClient();
            Assert.Equal("CURSOR_FOREIGN", (await PostAsync(foreign, "reports", query, HttpStatusCode.Conflict))["code"]!.ToString());
            await store.ApplyRetentionAsync(new(Start.AddSeconds(2)), Token);
            Assert.Equal("CURSOR_RETENTION", (await PostAsync(client, "reports", query, HttpStatusCode.Gone))["code"]!.ToString());
            ((FakeTimeProvider)host.Clock).Advance(TimeSpan.FromMinutes(15));
            Assert.Equal("CURSOR_EXPIRED", (await PostAsync(client, "reports", query, HttpStatusCode.Gone))["code"]!.ToString());
        }
        finally
        {
            directory.Delete(true);
        }
    }

    private static async Task<JsonNode> GetAsync(HttpClient client, string path, HttpStatusCode status = HttpStatusCode.OK)
    {
        using var response = await client.GetAsync(Route(path), Token);
        Assert.Equal(status, response.StatusCode);
        return (await response.Content.ReadFromJsonAsync<JsonNode>(Token))!;
    }

    [Fact]
    public async Task ReconnectBeforeMaintenanceHasDurableCoverage()
    {
        using var directory = new TempHistoryDirectory();
        await using var host = Open(Path.Combine(directory.Path, "checkpoint.sqlite"), 1);
        await host.WaitUntilReadyAsync();
        using var client = host.CreateClient();
        var store = host.Services.GetRequiredService<IHistoryStore>();
        var after = await store.GetPositionAsync(Token);
        host.Provider.Emit(Fixtures.Report("valid-unit-a-1"));
        await Eventually.TrueAsync(() => host.Runtime.Data!.Processor.Counters.Accepted == 1, "admitted");
        var clock = (FakeTimeProvider)host.Clock;
        await Eventually.TrueAsync(async () => await store.GetPositionAsync(Token) != after, "committed");
        clock.Advance(TimeSpan.FromSeconds(1));
        var end = clock.GetUtcNow();
        Assert.True(end < Start.AddSeconds(70));
        var availability = await GetAsync(client, $"availability?from=1970-01-01T00:00:10Z&to={end.UtcDateTime:O}");
        Assert.Equal("complete", availability["receiptCoverage"]!["status"]!.ToString());
        var page = await PostAsync(client, "recovery", new { after, through = availability["committedPosition"] });
        Assert.Single(page["items"]!.AsArray());
    }

    [Fact]
    public async Task ParentTransitionsFromPendingToDurableThenExpired()
    {
        var directory = Directory.CreateTempSubdirectory();
        try
        {
            var path = Path.Combine(directory.FullName, "parents.sqlite");
            string parent;
            await using (var host = Open(path))
            {
                await host.WaitUntilReadyAsync();
                using var client = host.CreateClient();
                var first = Fixtures.Report("valid-unit-a-1");
                host.Provider.Emit(first);
                var live = host.Runtime.Data!.Live;
                await Eventually.TrueAsync(() => host.Runtime.Data!.Processor.Counters.Accepted == 1, "live before flush");
                parent = "reports/" + live.QueryReportArrival(first.ProviderId, first.EntityId, first.ReportId)!.ObservationRef;
                var clock = (FakeTimeProvider)host.Clock;
                clock.Advance(TimeSpan.FromSeconds(1));
                Assert.Equal("PARENT_PENDING", (await GetAsync(client, parent, HttpStatusCode.Conflict))["code"]!.ToString());
                Assert.Equal("PARENT_UNKNOWN", (await GetAsync(client, "reports/missing", HttpStatusCode.NotFound))["code"]!.ToString());
                Assert.Equal(1000, (await GetAsync(client, "availability"))["recordingLagMs"]!.GetValue<double>());
                clock.Advance(TimeSpan.FromSeconds(61));
                var store = host.Services.GetRequiredService<IHistoryStore>();
                await Eventually.TrueAsync(async () => (await store.LookupParentAsync(parent[8..], Token)).Status == ParentStatus.Committed, "flush");
                Assert.NotNull((await GetAsync(client, parent))["schema"]);
            }
            await using var restarted = Open(path);
            await restarted.WaitUntilReadyAsync();
            using var second = restarted.CreateClient();
            Assert.Equal(parent[8..], (await GetAsync(second, parent))["item"]!["report"]!["observationRef"]!.ToString());
            await restarted.Services.GetRequiredService<IHistoryStore>().ApplyRetentionAsync(new(Start.AddSeconds(11)), Token);
            Assert.Equal("PARENT_EXPIRED", (await GetAsync(second, parent, HttpStatusCode.Gone))["code"]!.ToString());
            var empty = await PostAsync(second, "reports", new
            {
                streams = new[] { new { providerId = "demo.uav-a", entityId = "unit-a", reportId = "a.overview" } },
                from = "1970-01-01T00:00:00Z",
                to = "1970-01-01T00:00:12Z"
            });
            Assert.Empty(empty["items"]![0]!["items"]!.AsArray());
            Assert.Equal("partial", empty["metadata"]!["receiptCoverage"]!["status"]!.ToString());
        }
        finally
        {
            directory.Delete(true);
        }
    }

    [Fact]
    public async Task RecoveryPinsCommittedBoundaryAndRejectsUnusablePositions()
    {
        var directory = Directory.CreateTempSubdirectory();
        try
        {
            await using var host = Open(Path.Combine(directory.FullName, "recovery.sqlite"));
            await host.WaitUntilReadyAsync();
            using var client = host.CreateClient();
            var store = host.Services.GetRequiredService<IHistoryStore>();
            await store.SaveCatalogAsync(Catalog("r1"), Token);
            var after = await store.WriteBatchAsync([Sample(1)], Token);
            var end = await store.WriteBatchAsync([Sample(2), Sample(3)], Token);
            var first = await PostAsync(client, "recovery", new { after, limit = 1 });
            Assert.True(first["hasMore"]!.GetValue<bool>());
            Assert.Equal(end.Token, first["through"]!["token"]!.ToString());
            var item = Assert.Single(first["items"]!.AsArray())!;
            Assert.Equal("ref-2", item["report"]!["observationRef"]!.ToString());
            Assert.Equal("ref-2", Assert.Single(item["signals"]!.AsArray())!["observationRef"]!.ToString());
            await store.WriteBatchAsync([Sample(4)], Token);
            var next = await PostAsync(client, "recovery", new { after = item["position"], through = first["through"] });
            Assert.False(next["hasMore"]!.GetValue<bool>());
            Assert.Equal("ref-3", Assert.Single(next["items"]!.AsArray())!["report"]!["observationRef"]!.ToString());
            var foreign = await PostAsync(client, "recovery", new { after = after with { Lineage = "other" } }, HttpStatusCode.Conflict);
            Assert.Equal("CHECKPOINT_FOREIGN", foreign["code"]!.ToString());
            await PostAsync(client, "recovery", new { cursor = "abc" }, HttpStatusCode.BadRequest);
            await PostAsync(client, "recovery", new { after, cursor = "abc" }, HttpStatusCode.BadRequest);
            await store.ApplyRetentionAsync(new(Start.AddSeconds(2)), Token);
            var expired = await PostAsync(client, "recovery", new { after }, HttpStatusCode.Gone);
            Assert.Equal("CHECKPOINT_EXPIRED", expired["code"]!.ToString());
        }
        finally
        {
            directory.Delete(true);
        }
    }

    [Fact]
    public async Task GlobalCeilingPaginatesAcrossStreams()
    {
        var directory = Directory.CreateTempSubdirectory();
        try
        {
            await using var host = Open(Path.Combine(directory.FullName, "ceiling.sqlite"));
            await host.WaitUntilReadyAsync();
            var store = host.Services.GetRequiredService<IHistoryStore>();
            await store.SaveCatalogAsync(Catalog("r1"), Token);
            var fixture = JsonNode.Parse(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "fixtures", "history-api", "raw.json")))!;
            var maximum = fixture["maximum"]!.GetValue<int>();
            await store.WriteBatchAsync([.. Enumerable.Range(1, maximum).Select(i =>
                i % 2 == 0 ? Sample(i) : Occurrence(Sample(i).Report with { EntityId = "b" }))], Token);
            await store.WriteBatchAsync([Sample(maximum + 1)], Token);
            using var client = host.CreateClient();
            var query = fixture["query"]!;
            query["from"] = "1970-01-01T00:00:00Z";
            query["to"] = "1970-01-02T00:00:00Z";
            var page = await PostAsync(client, "signals", query);
            Assert.True(page["hasMore"]!.GetValue<bool>());
            query["cursor"] = page["nextCursor"]!.ToString();
            var last = await PostAsync(client, "signals", query);
            Assert.False(last["hasMore"]!.GetValue<bool>());
            Assert.Null(last["nextCursor"]);
            Assert.Equal("ref-10001", Assert.Single(last["items"]![0]!["items"]!.AsArray())!["observation"]!["observationRef"]!.ToString());
            Assert.Equal(5000, page["items"]![0]!["items"]!.AsArray().Count);
            Assert.Equal(5000, page["items"]![1]!["items"]!.AsArray().Count);
        }
        finally
        {
            directory.Delete(true);
        }
    }
}
