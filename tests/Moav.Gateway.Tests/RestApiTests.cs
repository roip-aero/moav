using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Moav.Contracts.Catalog;
using Moav.Contracts.Errors;
using Moav.Contracts.Identity;
using Moav.Contracts.Observations;
using Moav.Contracts.Quality;
using Moav.Contracts.Serialization;
using Moav.Contracts.System;

namespace Moav.Gateway.Tests;

public sealed class RestApiTests(ProviderGatewayFactory factory) : IClassFixture<ProviderGatewayFactory>, IAsyncLifetime
{
    private const string ProviderA = "demo.uav-a";
    private const string Revision = "demo-a-r1";

    private readonly HttpClient client = factory.CreateClient();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task OpenApi_describes_rest_routes_and_custom_wire_types()
    {
        var document = await GetAsync<JsonElement>("/openapi/v1.json");
        var paths = document.GetProperty("paths");
        foreach (var route in new[] { "system/info", "catalog", "reports", "signals", "entities", "reports/{id}", "signals/{id}", "entities/{id}" })
        {
            var response = paths.GetProperty("/api/v1/" + route).GetProperty("get").GetProperty("responses").GetProperty("200");
            Assert.True(response.GetProperty("content").GetProperty("application/json").TryGetProperty("schema", out _));
        }

        Assert.True(paths.GetProperty("/api/v1/current/signals/query").GetProperty("post").TryGetProperty("requestBody", out _));
        var catalog = paths.GetProperty("/api/v1/catalog").GetProperty("get");
        Assert.True(catalog.GetProperty("responses").GetProperty("200").GetProperty("headers").TryGetProperty("ETag", out _));
        Assert.Contains(catalog.GetProperty("parameters").EnumerateArray(), p => p.GetProperty("name").GetString() == "If-None-Match");
        var schemas = document.GetProperty("components").GetProperty("schemas");
        var key = schemas.GetProperty("StreamKey");
        Assert.Equal(["providerId", "entityId", "signalId"], key.GetProperty("properties").EnumerateObject().Select(p => p.Name));
        Assert.Equal(["providerId", "signalId"], key.GetProperty("required").EnumerateArray().Select(p => p.GetString()));
        var observation = schemas.GetProperty("SignalObservation").GetProperty("properties");
        Assert.Equal("string", observation.GetProperty("ingestionSequence").GetProperty("type").GetString());
        Assert.Equal("array", schemas.GetProperty("ObservationFlags").GetProperty("type").GetString());
    }

    [Fact]
    public async Task Descriptor_search_filters_before_paging_and_combines_with_source()
    {
        var signals = await GetAsync<Page<SignalDescriptor>>("/api/v1/signals?limit=1&search=ING%20x");
        Assert.Equal("a.reading-x", Assert.Single(signals.Items).Id);
        Assert.False(signals.HasMore);
        var entities = await GetAsync<Page<EntityDescriptor>>("/api/v1/entities?search=IT-A2");
        Assert.Equal("unit-a2", Assert.Single(entities.Items).Id);
        Assert.Empty((await GetAsync<Page<ReportDescriptor>>("/api/v1/reports?search=missing")).Items);
        Assert.Single((await GetAsync<Page<ReportDescriptor>>("/api/v1/reports?search=fictional")).Items);
        Assert.Empty((await GetAsync<Page<SignalDescriptor>>("/api/v1/signals?search=level&providerId=other")).Items);
    }

    [Fact]
    public async Task Posting_to_catalog_returns_a_complete_method_not_allowed_problem()
    {
        using var response = await client.PostAsync(new Uri("/api/v1/catalog", UriKind.Relative), null, Ct);

        var problem = await Problems.AssertAsync(response, HttpStatusCode.MethodNotAllowed, "METHOD_NOT_ALLOWED");
        Assert.Equal("https://tools.ietf.org/html/rfc9110#section-15.5.6", problem.GetProperty("type").GetString());
        Assert.Equal("Method Not Allowed", problem.GetProperty("title").GetString());
        Assert.Equal("The requested HTTP method is not supported for this resource.", problem.GetProperty("detail").GetString());
    }

    private sealed class OtherInstanceFactory() : ProviderGatewayFactory(new() { ["Provider:InstanceId"] = "synthetic-other" });

    [Theory]
    [InlineData("/api/v1/catalog")]
    [InlineData("/api/v1/catalog?view=full")]
    public async Task Catalog_etag_changes_with_the_provider_instance(string path)
    {
        var uri = new Uri(path, UriKind.Relative);
        using var original = await client.GetAsync(uri, Ct);
        await using var other = new OtherInstanceFactory();
        await other.WaitUntilReadyAsync();
        using var otherClient = other.CreateClient();
        using var conditional = new HttpRequestMessage(HttpMethod.Get, uri);
        conditional.Headers.IfNoneMatch.Add(Assert.IsType<EntityTagHeaderValue>(original.Headers.ETag));

        using var response = await otherClient.SendAsync(conditional, Ct);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.NotNull(response.Headers.ETag);
        Assert.NotEqual(original.Headers.ETag, response.Headers.ETag);
        var manifest = await response.Content.ReadFromJsonAsync<CatalogManifest>(MoavJson.Options, Ct);
        Assert.Equal("synthetic-other", manifest!.AdapterInstanceId);
        Assert.Equal(Revision, manifest.Revision);
    }

    public async ValueTask InitializeAsync() => await factory.WaitUntilReadyAsync();

    public ValueTask DisposeAsync()
    {
        client.Dispose();
        return ValueTask.CompletedTask;
    }

    [Fact]
    public async Task Ready_probe_is_healthy_once_the_catalog_validated_and_the_provider_started()
    {
        using var response = await client.GetAsync(new Uri("/health/ready", UriKind.Relative), Ct);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync(Ct));
        var provider = body.RootElement.GetProperty("entries").GetProperty("provider");
        Assert.Equal("Healthy", provider.GetProperty("status").GetString());
    }

    [Fact]
    public async Task System_info_describes_session_adapter_sources_revision_features_and_limits()
    {
        var info = await GetAsync<SystemInfo>("/api/v1/system/info");

        Assert.Matches("^gw-[0-9a-f]{12}$", info.GatewaySessionId);
        Assert.Equal(factory.Runtime.GatewaySessionId, info.GatewaySessionId);
        Assert.Equal(ApiVersions.Current, info.ApiVersion);
        Assert.False(string.IsNullOrEmpty(info.GatewayVersion));
        Assert.Equal("synthetic-uav-a", info.AdapterInstanceId);
        Assert.Equal([ProviderA], info.ProviderIds);
        Assert.Equal(Revision, info.CatalogRevision);
        Assert.Contains("signals.current", info.Features);
        Assert.Contains("signals.live", info.Features);
        Assert.Equal(new GatewayLimits(500, 500, 50, 256 * 1024), info.Limits);
    }

    [Fact]
    public async Task Catalog_manifest_has_a_revision_etag_and_honours_if_none_match()
    {
        using var response = await client.GetAsync(new Uri("/api/v1/catalog", UriKind.Relative), Ct);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var etag = Assert.IsType<EntityTagHeaderValue>(response.Headers.ETag);
        var text = await response.Content.ReadAsStringAsync(Ct);
        var manifest = JsonSerializer.Deserialize<CatalogManifest>(text, MoavJson.Options)!;
        Assert.Equal(Revision, manifest.Revision);
        Assert.Equal("synthetic-uav-a", manifest.AdapterInstanceId);
        Assert.Equal(ProviderA, Assert.Single(manifest.Sources).ProviderId);
        Assert.Equal(4, manifest.Signals.Count);
        Assert.Null(manifest.Schemas);

        using var conditional = new HttpRequestMessage(HttpMethod.Get, new Uri("/api/v1/catalog", UriKind.Relative));
        conditional.Headers.IfNoneMatch.Add(etag);
        using var notModified = await client.SendAsync(conditional, Ct);
        Assert.Equal(HttpStatusCode.NotModified, notModified.StatusCode);
        Assert.Equal(etag, notModified.Headers.ETag);

        using var stale = new HttpRequestMessage(HttpMethod.Get, new Uri("/api/v1/catalog", UriKind.Relative));
        stale.Headers.IfNoneMatch.Add(new EntityTagHeaderValue("\"other-revision\""));
        using var changed = await client.SendAsync(stale, Ct);
        Assert.Equal(HttpStatusCode.OK, changed.StatusCode);
    }

    [Fact]
    public async Task Catalog_full_view_includes_schemas_and_unknown_view_is_rejected()
    {
        var full = await GetAsync<CatalogManifest>("/api/v1/catalog?view=full");
        Assert.NotNull(full.Schemas);
        Assert.NotEmpty(full.Schemas);

        using var invalid = await client.GetAsync(new Uri("/api/v1/catalog?view=everything", UriKind.Relative), Ct);
        await Problems.AssertAsync(invalid, HttpStatusCode.BadRequest, ErrorCodes.ValidationFailed);
    }

    [Fact]
    public async Task Signals_are_paged_in_catalog_order_and_the_cursor_round_trips()
    {
        var manifest = await GetAsync<CatalogManifest>("/api/v1/catalog");

        var first = await GetAsync<Page<SignalDescriptor>>("/api/v1/signals?limit=3");
        Assert.Equal(3, first.Items.Count);
        Assert.True(first.HasMore);
        Assert.Equal(Revision, first.Revision);
        Assert.NotNull(first.NextCursor);

        var second = await GetAsync<Page<SignalDescriptor>>($"/api/v1/signals?limit=3&cursor={Uri.EscapeDataString(first.NextCursor)}");
        Assert.False(second.HasMore);
        Assert.Null(second.NextCursor);

        Assert.Equal(manifest.Signals.Select(s => s.Id), first.Items.Concat(second.Items).Select(s => s.Id));

        var all = await GetAsync<Page<SignalDescriptor>>("/api/v1/signals");
        Assert.Equal(manifest.Signals.Count, all.Items.Count);
        Assert.False(all.HasMore);
    }

    [Fact]
    public async Task Collections_filter_by_provider()
    {
        var mine = await GetAsync<Page<EntityDescriptor>>($"/api/v1/entities?providerId={ProviderA}");
        Assert.Equal(["unit-a", "unit-a2"], mine.Items.Select(e => e.Id));
        Assert.All(mine.Items, e => Assert.Equal(ProviderA, e.ProviderId));

        var others = await GetAsync<Page<SignalDescriptor>>("/api/v1/signals?providerId=demo.elsewhere");
        Assert.Empty(others.Items);
        Assert.False(others.HasMore);

        var reports = await GetAsync<Page<ReportDescriptor>>($"/api/v1/reports?providerId={ProviderA}");
        Assert.Equal("a.overview", Assert.Single(reports.Items).Id);
    }

    [Fact]
    public async Task Entities_page_one_at_a_time()
    {
        var first = await GetAsync<Page<EntityDescriptor>>("/api/v1/entities?limit=1");
        var second = await GetAsync<Page<EntityDescriptor>>($"/api/v1/entities?limit=1&cursor={Uri.EscapeDataString(first.NextCursor!)}");

        Assert.Equal("unit-a", Assert.Single(first.Items).Id);
        Assert.Equal("unit-a2", Assert.Single(second.Items).Id);
        Assert.False(second.HasMore);
    }

    [Theory]
    [InlineData("/api/v1/signals?cursor=not-a-cursor")]
    [InlineData("/api/v1/signals?cursor=")]
    [InlineData("/api/v1/entities?cursor=b3RoZXItcmV2aXNpb258Mg")]
    [InlineData("/api/v1/signals?limit=0")]
    [InlineData("/api/v1/signals?limit=501")]
    [InlineData("/api/v1/signals?limit=many")]
    public async Task Invalid_paging_parameters_are_rejected(string path)
    {
        using var response = await client.GetAsync(new Uri(path, UriKind.Relative), Ct);

        await Problems.AssertAsync(response, HttpStatusCode.BadRequest, ErrorCodes.ValidationFailed);
    }

    [Fact]
    public async Task Individual_descriptors_are_returned_and_unknown_ids_are_not_found()
    {
        var signal = await GetAsync<SignalDescriptor>("/api/v1/signals/a.level");
        Assert.Equal(ProviderA, signal.ProviderId);
        Assert.Equal("a.overview", signal.ReportId);

        var report = await GetAsync<ReportDescriptor>($"/api/v1/reports/a.overview?providerId={ProviderA}");
        Assert.True(report.EntityScoped);

        var entity = await GetAsync<EntityDescriptor>($"/api/v1/entities/unit-a?providerId={ProviderA}");
        Assert.Equal("unit-a", entity.Id);

        using var unknownSignal = await client.GetAsync(new Uri("/api/v1/signals/a.missing", UriKind.Relative), Ct);
        await Problems.AssertAsync(unknownSignal, HttpStatusCode.NotFound, ErrorCodes.NotFound);

        using var wrongProvider = await client.GetAsync(new Uri("/api/v1/reports/a.overview?providerId=demo.elsewhere", UriKind.Relative), Ct);
        await Problems.AssertAsync(wrongProvider, HttpStatusCode.NotFound, ErrorCodes.NotFound);

        using var unknownEntity = await client.GetAsync(new Uri($"/api/v1/entities/unit-z?providerId={ProviderA}", UriKind.Relative), Ct);
        await Problems.AssertAsync(unknownEntity, HttpStatusCode.NotFound, ErrorCodes.NotFound);
    }

    [Fact]
    public async Task Entity_lookup_requires_a_provider()
    {
        using var response = await client.GetAsync(new Uri("/api/v1/entities/unit-a", UriKind.Relative), Ct);

        await Problems.AssertAsync(response, HttpStatusCode.BadRequest, ErrorCodes.AmbiguousTarget);
    }

    [Fact]
    public async Task Current_query_returns_items_in_request_order()
    {
        StreamKey[] streams =
        [
            new(ProviderA, "unit-a2", "a.phase"),
            new(ProviderA, "unit-a", "a.level"),
            new(ProviderA, "unit-a", "a.available"),
            new(ProviderA, "unit-a2", "a.level"),
        ];

        using var response = await client.PostAsJsonAsync(new Uri("/api/v1/current/signals/query", UriKind.Relative), new CurrentSignalsQuery(streams), MoavJson.Options, Ct);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var result = (await response.Content.ReadFromJsonAsync<CurrentSignalsResult>(MoavJson.Options, Ct))!;
        Assert.Equal(factory.Runtime.GatewaySessionId, result.GatewaySessionId);
        Assert.Equal(Revision, result.CatalogRevision);
        Assert.Equal(streams, result.Items.Select(i => new StreamKey(i.ProviderId, i.EntityId, i.SignalId)));
        Assert.All(result.Items, item =>
        {
            // A stream may legitimately not have been received yet; otherwise its latest matches the stream.
            if (item.Latest is { } latest)
            {
                Assert.Equal(item.SignalId, latest.SignalId);
                Assert.Equal(item.EntityId, latest.EntityId);
                Assert.Equal(Revision, latest.CatalogRevision);
            }
            else
            {
                Assert.Equal(Freshness.NeverReceived, item.Freshness);
            }
        });
    }

    [Fact]
    public async Task Current_query_uses_the_shared_wire_contract()
    {
        const string body = "{\"streams\":[{\"providerId\":\"demo.uav-a\",\"entityId\":\"unit-a\",\"signalId\":\"a.level\"}]}";
        JsonElement latest = default;

        await Eventually.TrueAsync(async () =>
        {
            using var content = new StringContent(body, Encoding.UTF8, "application/json");
            using var response = await client.PostAsync(new Uri("/api/v1/current/signals/query", UriKind.Relative), content, Ct);
            using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync(Ct));
            var item = document.RootElement.GetProperty("items")[0];
            if (!item.TryGetProperty("latest", out var found))
            {
                return false;
            }

            latest = found.Clone();
            return true;
        }, "a first observation");

        Assert.Equal(JsonValueKind.String, latest.GetProperty("ingestionSequence").ValueKind);
        Assert.Equal("present", latest.GetProperty("availability").GetString());
        Assert.Equal("valid", latest.GetProperty("validity").GetString());
        Assert.Equal(JsonValueKind.Number, latest.GetProperty("value").ValueKind);
        Assert.EndsWith("Z", latest.GetProperty("receivedTimestamp").GetString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Current_query_rejects_every_invalid_stream_with_its_reason()
    {
        StreamKey[] streams =
        [
            new(ProviderA, "unit-a", "a.level"),
            new(ProviderA, "unit-a", "a.missing"),
            new(ProviderA, null, "a.level"),
            new("Not Valid", "unit-a", "a.level"),
        ];

        using var response = await client.PostAsJsonAsync(new Uri("/api/v1/current/signals/query", UriKind.Relative), new CurrentSignalsQuery(streams), MoavJson.Options, Ct);

        var problem = await Problems.AssertAsync(response, HttpStatusCode.BadRequest, ErrorCodes.ValidationFailed);
        var errors = problem.GetProperty(ProblemExtensions.Errors).EnumerateArray().ToList();
        Assert.Equal(
            [ErrorCodes.UnknownStream, ErrorCodes.AmbiguousTarget, ErrorCodes.InvalidIdentifier],
            errors.Select(e => e.GetProperty("code").GetString()));
        Assert.Equal("a.missing", errors[0].GetProperty("stream").GetProperty("signalId").GetString());
        Assert.False(errors[1].GetProperty("stream").TryGetProperty("entityId", out _));
        Assert.All(errors, e => Assert.False(string.IsNullOrEmpty(e.GetProperty("detail").GetString())));
    }

    [Fact]
    public async Task Current_query_uses_the_shared_code_when_every_stream_fails_alike()
    {
        var query = new CurrentSignalsQuery([new(ProviderA, "unit-a", "a.missing"), new(ProviderA, "unit-zz", "a.level")]);

        using var response = await client.PostAsJsonAsync(new Uri("/api/v1/current/signals/query", UriKind.Relative), query, MoavJson.Options, Ct);

        var problem = await Problems.AssertAsync(response, HttpStatusCode.BadRequest, ErrorCodes.UnknownStream);
        Assert.Equal(2, problem.GetProperty(ProblemExtensions.Errors).GetArrayLength());
    }

    [Theory]
    [InlineData("{\"streams\":[]}")]
    [InlineData("{}")]
    [InlineData("{\"streams\":[null]}")]
    public async Task Current_query_requires_streams(string body)
    {
        using var content = new StringContent(body, Encoding.UTF8, "application/json");

        using var response = await client.PostAsync(new Uri("/api/v1/current/signals/query", UriKind.Relative), content, Ct);

        await Problems.AssertAsync(response, HttpStatusCode.BadRequest, ErrorCodes.ValidationFailed);
    }

    [Fact]
    public async Task Current_query_enforces_the_stream_limit()
    {
        var streams = Enumerable.Range(0, 501).Select(_ => new StreamKey(ProviderA, "unit-a", "a.level")).ToList();

        using var response = await client.PostAsJsonAsync(new Uri("/api/v1/current/signals/query", UriKind.Relative), new CurrentSignalsQuery(streams), MoavJson.Options, Ct);

        await Problems.AssertAsync(response, HttpStatusCode.BadRequest, ErrorCodes.LimitExceeded);
    }

    [Theory]
    [InlineData("{\"streams\":[", "application/json")]
    [InlineData("not json", "application/json")]
    [InlineData("{\"streams\":\"a.level\"}", "application/json")]
    [InlineData("", "application/json")]
    public async Task Malformed_json_is_a_validation_failure(string body, string contentType)
    {
        using var content = new StringContent(body, Encoding.UTF8, contentType);

        using var response = await client.PostAsync(new Uri("/api/v1/current/signals/query", UriKind.Relative), content, Ct);

        var problem = await Problems.AssertAsync(response, HttpStatusCode.BadRequest, ErrorCodes.ValidationFailed);
        Assert.DoesNotContain("exception", problem.GetRawText(), StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Wrong_content_type_is_rejected_as_a_problem()
    {
        using var content = new StringContent("{\"streams\":[]}", Encoding.UTF8, "text/plain");

        using var response = await client.PostAsync(new Uri("/api/v1/current/signals/query", UriKind.Relative), content, Ct);

        await Problems.AssertAsync(response, HttpStatusCode.UnsupportedMediaType, ErrorCodes.ValidationFailed);
    }

    private async Task<T> GetAsync<T>(string path)
    {
        using var response = await client.GetAsync(new Uri(path, UriKind.Relative), Ct);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("application/json", response.Content.Headers.ContentType?.MediaType);
        return (await response.Content.ReadFromJsonAsync<T>(MoavJson.Options, Ct))!;
    }
}
