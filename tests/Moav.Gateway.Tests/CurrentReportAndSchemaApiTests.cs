using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json.Nodes;
using Moav.Contracts.Errors;

namespace Moav.Gateway.Tests;

/// <summary><c>POST /current/reports/query</c> and <c>GET /schemas/{schemaId}/versions/{version}</c>.</summary>
public sealed class CurrentReportAndSchemaApiTests
{
    private const string Route = "/api/v1/current/reports/query";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static object Key(string providerId = "demo.uav-a", string? entityId = "unit-a", string reportId = "a.overview") =>
        new { providerId, entityId, reportId };

    private static async Task<HttpResponseMessage> QueryAsync(HttpClient client, params object?[] streams) =>
        await client.PostAsJsonAsync(new Uri(Route, UriKind.Relative), new { streams }, Ct);

    private static async Task<JsonNode> ItemsAsync(HttpClient client, params object?[] streams)
    {
        using var response = await QueryAsync(client, streams);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return (await response.Content.ReadFromJsonAsync<JsonNode>(Ct))!;
    }

    [Fact]
    public async Task Returns_each_explicit_entity_and_lists_unavailable_streams_without_a_report()
    {
        await using var factory = new ScriptedGatewayFactory(new(Fixtures.Catalog()));
        await factory.WaitUntilReadyAsync();
        using var client = factory.CreateClient();
        Assert.True(factory.Runtime.Data!.Processor.Process(Fixtures.Report("valid-unit-a-1")).Accepted);

        var body = await ItemsAsync(client, Key(entityId: "unit-a2"), Key());

        Assert.Equal(factory.Runtime.GatewaySessionId, body["gatewaySessionId"]!.ToString());
        Assert.Equal("demo-a-r1", body["catalogRevision"]!.ToString());
        var items = body["items"]!.AsArray();
        Assert.Equal(["unit-a2", "unit-a"], items.Select(item => item!["entityId"]!.ToString()));
        Assert.False(items[0]!.AsObject().ContainsKey("latest"));
        Assert.Equal("unit-a", items[1]!["latest"]!["entityId"]!.ToString());
        Assert.NotNull(items[1]!["latest"]!["data"]);
    }

    [Fact]
    public async Task Serves_state_restored_from_history_with_its_provenance()
    {
        var directory = Directory.CreateTempSubdirectory();
        try
        {
            var settings = new Dictionary<string, string?>
            {
                ["History:Enabled"] = "true",
                ["History:Path"] = Path.Combine(directory.FullName, "restore.sqlite"),
            };
            string previousSession;
            await using (var first = new ScriptedGatewayFactory(new(Fixtures.Catalog()), settings))
            {
                await first.WaitUntilReadyAsync();
                previousSession = first.Runtime.GatewaySessionId;
                first.Provider.Emit(Fixtures.Report("valid-unit-a-1"));
                await Eventually.TrueAsync(
                    () => first.Runtime.Data!.Live.QueryReport("demo.uav-a", "unit-a", "a.overview") is not null, "admission");
            }

            await using var second = new ScriptedGatewayFactory(new(Fixtures.Catalog()), settings);
            await second.WaitUntilReadyAsync();
            using var client = second.CreateClient();
            var latest = (await ItemsAsync(client, Key()))["items"]![0]!["latest"]!;

            Assert.Equal(previousSession, latest["restoredFrom"]!["gatewaySessionId"]!.ToString());
            Assert.Equal(second.Runtime.GatewaySessionId, latest["gatewaySessionId"]!.ToString());
            Assert.Equal("0", latest["ingestionSequence"]!.ToString());
        }
        finally
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            directory.Delete(true);
        }
    }

    [Theory]
    [InlineData("unknown.provider", "unit-a", "a.overview", ErrorCodes.UnknownStream)]
    [InlineData("demo.uav-a", null, "a.overview", ErrorCodes.AmbiguousTarget)]
    [InlineData("demo.uav-a", "unit-z", "a.overview", ErrorCodes.UnknownStream)]
    [InlineData("demo.uav-a", "unit-a", "a.missing", ErrorCodes.UnknownStream)]
    [InlineData("demo.uav-a", "unit-a", "", ErrorCodes.InvalidIdentifier)]
    public async Task Rejects_an_invalid_selection_with_its_reason(string providerId, string? entityId, string reportId, string code)
    {
        await using var factory = new ScriptedGatewayFactory(new(Fixtures.Catalog()));
        await factory.WaitUntilReadyAsync();
        using var client = factory.CreateClient();

        using var response = await QueryAsync(client, Key(), Key(providerId, entityId, reportId));

        var problem = await Problems.AssertAsync(response, HttpStatusCode.BadRequest, code);
        var rejection = Assert.Single(problem.GetProperty(ProblemExtensions.Errors).EnumerateArray());
        Assert.Equal(code, rejection.GetProperty("code").GetString());
        Assert.Equal(providerId, rejection.GetProperty("stream").GetProperty("providerId").GetString());
    }

    [Fact]
    public async Task Rejects_malformed_bodies_and_reports_every_invalid_stream()
    {
        await using var factory = new ScriptedGatewayFactory(new(Fixtures.Catalog()));
        await factory.WaitUntilReadyAsync();
        using var client = factory.CreateClient();

        foreach (var (body, mediaType, status) in new[]
        {
            ("{}", "application/json", HttpStatusCode.BadRequest),
            ("""{"streams":[]}""", "application/json", HttpStatusCode.BadRequest),
            ("""{"streams":[null]}""", "application/json", HttpStatusCode.BadRequest),
            ("""{"streams":"a.overview"}""", "application/json", HttpStatusCode.BadRequest),
            ("{", "application/json", HttpStatusCode.BadRequest),
            ("""{"streams":[]}""", "text/plain", HttpStatusCode.UnsupportedMediaType),
        })
        {
            using var content = new StringContent(body, Encoding.UTF8, mediaType);
            using var response = await client.PostAsync(new Uri(Route, UriKind.Relative), content, Ct);
            await Problems.AssertAsync(response, status, ErrorCodes.ValidationFailed);
        }

        using var mixed = await QueryAsync(client, Key(entityId: null), Key(reportId: "a.missing"));
        var problem = await Problems.AssertAsync(mixed, HttpStatusCode.BadRequest, ErrorCodes.ValidationFailed);
        Assert.Equal(2, problem.GetProperty(ProblemExtensions.Errors).GetArrayLength());
    }

    [Fact]
    public async Task Serves_an_immutable_schema_of_the_active_revision()
    {
        await using var factory = new ScriptedGatewayFactory(new(Fixtures.Catalog()));
        await factory.WaitUntilReadyAsync();
        using var client = factory.CreateClient();
        var expected = Assert.Single(Fixtures.Catalog().Schemas);

        foreach (var query in new[] { "", "?revision=demo-a-r1" })
        {
            var schema = await client.GetFromJsonAsync<JsonNode>(
                new Uri("/api/v1/schemas/a.overview/versions/1" + query, UriKind.Relative), Ct);
            Assert.Equal("a.overview", schema!["schemaId"]!.ToString());
            Assert.Equal(1, schema["version"]!.GetValue<int>());
            Assert.True(JsonNode.DeepEquals(JsonNode.Parse(expected.Schema.GetRawText()), schema["schema"]));
        }
    }

    [Theory]
    [InlineData("a.overview/versions/2", HttpStatusCode.NotFound, ErrorCodes.NotFound)]
    [InlineData("a.missing/versions/1", HttpStatusCode.NotFound, ErrorCodes.NotFound)]
    [InlineData("A.OVERVIEW/versions/1", HttpStatusCode.NotFound, ErrorCodes.NotFound)]
    [InlineData("a.overview/versions/0", HttpStatusCode.BadRequest, ErrorCodes.ValidationFailed)]
    [InlineData("a.overview/versions/latest", HttpStatusCode.BadRequest, ErrorCodes.ValidationFailed)]
    [InlineData("a.overview/versions/1?revision=demo-a-r0", HttpStatusCode.Conflict, ErrorCodes.CatalogRevisionUnavailable)]
    [InlineData("a.overview/versions/1?revision=", HttpStatusCode.Conflict, ErrorCodes.CatalogRevisionUnavailable)]
    public async Task Refuses_unknown_versions_and_other_catalog_revisions(string path, HttpStatusCode status, string code)
    {
        await using var factory = new ScriptedGatewayFactory(new(Fixtures.Catalog()));
        await factory.WaitUntilReadyAsync();
        using var client = factory.CreateClient();

        using var response = await client.GetAsync(new Uri("/api/v1/schemas/" + path, UriKind.Relative), Ct);

        await Problems.AssertAsync(response, status, code);
    }

    [Fact]
    public async Task Both_reads_are_unavailable_without_a_valid_catalog()
    {
        var catalog = Fixtures.Catalog();
        await using var factory = new ScriptedGatewayFactory(new(catalog with { Schemas = [] }));
        using var client = factory.CreateClient();

        using var reports = await QueryAsync(client, Key());
        await Problems.AssertAsync(reports, HttpStatusCode.ServiceUnavailable, ErrorCodes.ProviderUnavailable);
        using var schema = await client.GetAsync(new Uri("/api/v1/schemas/a.overview/versions/1", UriKind.Relative), Ct);
        await Problems.AssertAsync(schema, HttpStatusCode.ServiceUnavailable, ErrorCodes.ProviderUnavailable);
    }
}
