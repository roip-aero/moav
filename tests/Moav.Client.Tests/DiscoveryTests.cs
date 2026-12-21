using System.Net;
using System.Text.Json;
using Moav.Contracts.Catalog;
using Moav.Contracts.Errors;
using Moav.Contracts.Identity;
using Moav.Contracts.Quality;

namespace Moav.Client.Tests;

/// <summary>REST discovery and current queries against the real gateway serving the a-overview fixture.</summary>
public sealed class DiscoveryTests(KestrelGateway gateway) : IClassFixture<KestrelGateway>
{
    private const string ProviderA = "demo.uav-a";
    private const string Revision = "demo-a-r1";
    private static readonly string[] PhaseSymbols = ["idle", "survey", "return"];

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task System_info_reports_a_compatible_api_and_the_fixture_revision()
    {
        await using var client = gateway.CreateSdkClient();

        var info = await client.GetSystemInfoAsync(Ct);

        Assert.Equal("1.0", info.ApiVersion);
        Assert.Equal(gateway.Probe.GatewaySessionId, info.GatewaySessionId);
        Assert.Equal([ProviderA], info.ProviderIds);
        Assert.Equal(Revision, info.CatalogRevision);
    }

    [Fact]
    public async Task The_catalog_is_the_fixture_catalog()
    {
        await using var client = gateway.CreateSdkClient();

        var catalog = await client.GetCatalogAsync(cancellationToken: Ct);

        Assert.Equal(Revision, catalog.Revision);
        Assert.Equal(ProviderA, Assert.Single(catalog.Sources).ProviderId);
        Assert.Equal(["unit-a", "unit-a2"], catalog.Entities.Select(e => e.Id));
        Assert.Equal("a.overview", Assert.Single(catalog.Reports).Id);
        Assert.Equal(["a.level", "a.reading-x", "a.available", "a.phase"], catalog.Signals.Select(s => s.Id));
        var level = catalog.Signals[0];
        Assert.Equal(LogicalValueType.Int32, level.ValueType);
        Assert.Equal("count", level.Unit);
        Assert.Equal("/sampleLevel", level.ValuePath);
        var phase = catalog.Signals.Single(s => s.Id == "a.phase");
        Assert.Equal(LogicalValueType.Enum, phase.ValueType);
        Assert.Equal(["idle", "survey", "return"], phase.EnumValues);
        Assert.Null(catalog.Schemas);

        var full = await client.GetCatalogAsync(includeSchemas: true, Ct);
        Assert.Equal("a.overview", Assert.Single(full.Schemas!).SchemaId);
    }

    [Fact]
    public async Task The_catalog_is_revalidated_by_etag_and_served_from_the_cache_on_304()
    {
        var recorder = new RecordingHandler(new SocketsHttpHandler());
        using var http = new HttpClient(recorder);
        await using var client = new CommunicationClient(gateway.Options(), http);

        var first = await client.GetCatalogAsync(cancellationToken: Ct);
        var second = await client.GetCatalogAsync(cancellationToken: Ct);

        Assert.Same(first, second);
        Assert.Equal([HttpStatusCode.OK, HttpStatusCode.NotModified], recorder.Statuses);
        Assert.Null(recorder.IfNoneMatch[0]);
        Assert.NotNull(recorder.ETags[0]);
        Assert.Equal(recorder.ETags[0], recorder.IfNoneMatch[1]);
        Assert.All(recorder.ApplicationIds, id => Assert.Equal("client-tests", id));
    }

    [Fact]
    public async Task Paging_enumerates_all_four_signals_one_page_at_a_time()
    {
        await using var client = gateway.CreateSdkClient();

        var first = await client.GetSignalsAsync(ProviderA, limit: 1, cancellationToken: Ct);
        Assert.Single(first.Items);
        Assert.True(first.HasMore);
        Assert.NotNull(first.NextCursor);
        Assert.Equal(Revision, first.Revision);

        var paged = await client.EnumerateSignalsAsync(ProviderA, pageSize: 1, Ct).ToListAsync(Ct);
        var unpaged = await client.EnumerateSignalsAsync(cancellationToken: Ct).ToListAsync(Ct);

        Assert.Equal(["a.level", "a.reading-x", "a.available", "a.phase"], paged.Select(s => s.Id));
        Assert.Equal(paged.Select(s => s.Id), unpaged.Select(s => s.Id));
    }

    [Fact]
    public async Task Entities_reports_and_single_descriptors_are_discoverable()
    {
        await using var client = gateway.CreateSdkClient();

        var entities = await client.EnumerateEntitiesAsync(ProviderA, pageSize: 1, Ct).ToListAsync(Ct);
        Assert.Equal(["unit-a", "unit-a2"], entities.Select(e => e.Id));
        Assert.Equal(2, (await client.GetEntitiesAsync(cancellationToken: Ct)).Items.Count);
        Assert.Equal("Unit A2", (await client.GetEntityAsync(ProviderA, "unit-a2", Ct)).DisplayName);
        Assert.Equal("a.overview", Assert.Single((await client.GetReportsAsync(ProviderA, cancellationToken: Ct)).Items).Id);
        Assert.True((await client.GetReportAsync("a.overview", ProviderA, Ct)).EntityScoped);
        Assert.Equal("/phase", (await client.GetSignalAsync("a.phase", cancellationToken: Ct)).ValuePath);
    }

    [Fact]
    public async Task Gateway_problems_surface_as_api_exceptions()
    {
        await using var client = gateway.CreateSdkClient();

        var missing = await Assert.ThrowsAsync<MoavApiException>(() => client.GetEntityAsync(ProviderA, "unit-zz", Ct));
        Assert.Equal(HttpStatusCode.NotFound, missing.Status);
        Assert.Equal(ErrorCodes.NotFound, missing.Code);
        Assert.False(string.IsNullOrEmpty(missing.TraceId));

        var badLimit = await Assert.ThrowsAsync<MoavApiException>(() => client.GetSignalsAsync(limit: 0, cancellationToken: Ct));
        Assert.Equal(HttpStatusCode.BadRequest, badLimit.Status);
        Assert.Equal(ErrorCodes.ValidationFailed, badLimit.Code);

        var unknown = new StreamKey(ProviderA, "unit-a", "a.missing");
        var streams = await Assert.ThrowsAsync<MoavApiException>(() => client.QueryCurrentSignalsAsync([new StreamKey(ProviderA, "unit-a", "a.level"), unknown], Ct));
        Assert.Equal(HttpStatusCode.BadRequest, streams.Status);
        Assert.Equal(ErrorCodes.UnknownStream, streams.Code);
        var rejection = Assert.Single(streams.Rejections);
        Assert.Equal(unknown, rejection.Stream);
        Assert.Equal(ErrorCodes.UnknownStream, rejection.Code);
    }

    [Fact]
    public async Task The_current_query_returns_typed_state_for_every_requested_stream()
    {
        await using var client = gateway.CreateSdkClient();
        StreamKey[] streams =
        [
            new(ProviderA, "unit-a", "a.level"),
            new(ProviderA, "unit-a2", "a.level"),
            new(ProviderA, "unit-a", "a.phase"),
        ];

        // The provider produces every 50 ms; wait (bounded) until every stream has a value.
        Contracts.Observations.CurrentSignalsResult result = null!;
        await Eventually.TrueAsync(
            async () =>
            {
                result = await client.QueryCurrentSignalsAsync(streams, Ct);
                return result.Items.All(i => i.Latest is not null);
            },
            "every stream to be observed");

        Assert.Equal(gateway.Probe.GatewaySessionId, result.GatewaySessionId);
        Assert.Equal(Revision, result.CatalogRevision);
        Assert.Equal(streams, result.Items.Select(i => new StreamKey(i.ProviderId, i.EntityId, i.SignalId)));
        foreach (var level in result.Items.Where(i => i.SignalId == "a.level"))
        {
            AssertLevel(level.Latest!.Value);
            Assert.Equal(Availability.Present, level.Latest.Availability);
            Assert.NotNull(level.Latest.SourceTimestamp);
        }

        AssertPhase(result.Items[2].Latest!.Value);
    }

    internal static void AssertLevel(JsonElement? value)
    {
        Assert.NotNull(value);
        Assert.Equal(JsonValueKind.Number, value.Value.ValueKind);
        Assert.True(value.Value.TryGetInt32(out var level), $"{value} is not an integer.");
        Assert.InRange(level, 0, 1000);
    }

    internal static void AssertPhase(JsonElement? value)
    {
        Assert.NotNull(value);
        Assert.Equal(JsonValueKind.String, value.Value.ValueKind);
        Assert.Contains(value.Value.GetString(), PhaseSymbols);
    }

    private sealed class RecordingHandler(HttpMessageHandler inner) : DelegatingHandler(inner)
    {
        public List<HttpStatusCode> Statuses { get; } = [];

        public List<string?> IfNoneMatch { get; } = [];

        public List<string?> ETags { get; } = [];

        public List<string?> ApplicationIds { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            IfNoneMatch.Add(request.Headers.IfNoneMatch.SingleOrDefault()?.ToString());
            ApplicationIds.Add(request.Headers.TryGetValues("X-Moav-Application-Id", out var values) ? values.Single() : null);
            var response = await base.SendAsync(request, cancellationToken);
            Statuses.Add(response.StatusCode);
            ETags.Add(response.Headers.ETag?.ToString());
            return response;
        }
    }
}
