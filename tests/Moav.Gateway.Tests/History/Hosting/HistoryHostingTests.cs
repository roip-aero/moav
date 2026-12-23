using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;
using Moav.Application.Ingestion;
using Moav.Contracts.Identity;
using Moav.Contracts.Observations;
using Moav.Contracts.Quality;
using Moav.Contracts.Serialization;
using Moav.Gateway.Composition;
using Moav.Gateway.Runtime;
using Moav.Infrastructure.Sqlite;
using Moav.Provider.Abstractions;

namespace Moav.Gateway.Tests.History.Hosting;

public sealed class HistoryHostingTests
{
    private sealed class RecordingHost(string path) : ProviderGatewayFactory(new()
    {
        ["History:Enabled"] = "true",
        ["History:Path"] = path,
        ["History:FlushIntervalMs"] = "60000",
    });

    [Theory]
    [InlineData("None", "true")]
    [InlineData("SyntheticUavA", "false")]
    public async Task InactiveHistoryOpensNoFileOrWorker(string provider, string enabled)
    {
        var path = Path.Combine(Path.GetTempPath(), Path.GetRandomFileName());
        await using var host = new ScriptedGatewayFactory(new(Fixtures.Catalog()), new()
        {
            ["Provider:Type"] = provider,
            ["History:Enabled"] = enabled,
            ["History:Path"] = path
        });
        if (host.Runtime.IsConfigured)
        {
            await host.WaitUntilReadyAsync();
        }
        Assert.Null(host.Services.GetRequiredService<HistoryRuntime>().Recorder);
        Assert.False(File.Exists(path));
    }

    [Fact]
    public async Task RestartRestoresEligibleStateWithoutAdmission()
    {
        var directory = Directory.CreateTempSubdirectory();
        try
        {
            var path = Path.Combine(directory.FullName, "restart.sqlite");
            var settings = new Dictionary<string, string?> { ["History:Path"] = path, ["History:Enabled"] = "true" };
            var first = Fixtures.Report("valid-unit-a-1");
            var clock = new FakeTimeProvider(first.SourceTimestamp!.Value);
            var catalog = Fixtures.Catalog();
            var schema = catalog.Schemas.Single();
            var definition = JsonNode.Parse(schema.Schema.GetRawText())!;
            definition["properties"]!["readings"]!.AsObject().Remove("required");
            catalog = catalog with { Schemas = [schema with { Schema = JsonSerializer.SerializeToElement(definition) }] };
            var key = new StreamKey(first.ProviderId, first.EntityId, "a.reading-x");
            IncomingReport Sample(string id, JsonElement payload, DateTimeOffset? source, string sessionId = "run-1") =>
                new(first.ProviderId, first.EntityId, first.ReportId, first.SchemaVersion, payload, source, sessionId, id);
            var missing = Sample("missing", JsonElement.Parse("""{"sampleLevel":40,"available":true,"phase":"survey","readings":{}}"""), first.SourceTimestamp);
            var measurement = clock.GetUtcNow().AddSeconds(1);
            string latest;
            string arrival;
            string original;
            string session;
            await using (var host = new ScriptedGatewayFactory(new(catalog), settings) { Clock = clock })
            {
                await host.WaitUntilReadyAsync();
                var live = host.Runtime.Data!.Live;
                session = host.Runtime.GatewaySessionId;
                host.Provider.Emit(first);
                await Eventually.TrueAsync(() => live.CommittedSequence == 1, "present");
                original = live.Query([key]).Single().Latest!.ObservationRef;
                clock.Advance(TimeSpan.FromSeconds(1));
                host.Provider.Emit(Sample("null", Fixtures.Report("valid-unit-a-null-reading").Data, first.SourceTimestamp));
                await Eventually.TrueAsync(() => live.CommittedSequence == 2, "null");
                clock.Advance(TimeSpan.FromSeconds(1));
                host.Provider.Emit(missing);
                host.Provider.Emit(Sample("late", first.Data, measurement.AddHours(-1)));
                host.Provider.Emit(first);
                await Eventually.TrueAsync(() => live.CommittedSequence == 5, "duplicate");
                latest = live.QueryReport(first.ProviderId, first.EntityId, first.ReportId)!.ObservationRef;
                arrival = live.QueryDiagnostics(key).LastArrival!.ObservationRef;
            }
            await using var restarted = new ScriptedGatewayFactory(new(catalog), settings) { Clock = clock };
            await restarted.WaitUntilReadyAsync();
            var data = restarted.Runtime.Data!;
            Assert.NotEqual(session, restarted.Runtime.GatewaySessionId);
            Assert.Equal(0, data.Processor.Counters.Accepted);
            Assert.Equal(0, data.Live.CommittedSequence);
            var state = data.Live.Query([key]).Single();
            Assert.Equal(Availability.Absent, state.Latest!.Availability);
            Assert.Equal(session, state.Latest.RestoredFrom!.GatewaySessionId);
            Assert.Equal(3, state.Latest.RestoredFrom.IngestionSequence);
            Assert.Equal(0, restarted.Services.GetRequiredService<HistoryRuntime>().Recorder!.Status.Accepted);
            using var client = restarted.CreateClient();
            var token = TestContext.Current.CancellationToken;
            using var response = await client.PostAsJsonAsync(new Uri("/api/v1/current/signals/query", UriKind.Relative),
                new CurrentSignalsQuery([key]), MoavJson.Options, token);
            response.EnsureSuccessStatusCode();
            var resultBody = await response.Content.ReadFromJsonAsync<CurrentSignalsResult>(MoavJson.Options, token);
            var wire = Assert.Single(resultBody!.Items).Latest!;
            Assert.Equal(resultBody.GatewaySessionId, wire.GatewaySessionId);
            Assert.Equal(state.Latest.RestoredFrom, wire.RestoredFrom);
            Assert.Equal(latest, wire.ObservationRef);
            Assert.Equal(latest, state.Latest.ObservationRef);
            Assert.Equal(first.SourceTimestamp, state.Latest.SourceTimestamp);
            Assert.Equal(clock.GetUtcNow(), state.Latest.ReceivedTimestamp);
            Assert.Equal(original, state.LastValid!.ObservationRef);
            Assert.Equal(1.25, state.LastValid.Value!.Value.GetDouble());
            Assert.Equal(measurement, data.Live.QueryDiagnostics(key).LastMeasurementReceived);
            Assert.Equal(arrival, data.Live.QueryDiagnostics(key).LastArrival!.ObservationRef);
            Assert.Equal(arrival, data.Live.QueryReportArrival(first.ProviderId, first.EntityId, first.ReportId)!.ObservationRef);
            Assert.Equal(latest, data.Live.QueryReport(first.ProviderId, first.EntityId, first.ReportId)!.ObservationRef);
            Assert.Equal(Freshness.Fresh, state.Freshness);
            clock.Advance(TimeSpan.FromSeconds(5));
            Assert.Equal(Freshness.Stale, data.Live.Query([key]).Single().Freshness);
            var earlier = Sample("new", first.Data, measurement.AddDays(-1), "new-start");
            var result = data.Processor.Process(new AdmittedReport(earlier, clock.GetUtcNow()) { SyntheticSessionGeneration = 1 });
            Assert.Equal(1, result.Report!.IngestionSequence);
            Assert.Equal(result.Report.ObservationRef, data.Live.Query([key]).Single().Latest!.ObservationRef);
        }
        finally
        {
            directory.Delete(true);
        }
    }

    [Fact]
    public async Task UnavailableStorageLeavesLiveQueriesReady()
    {
        var directory = Directory.CreateTempSubdirectory();
        try
        {
            await using var host = new RecordingHost(directory.FullName);
            await host.WaitUntilReadyAsync();
            Assert.True(host.Services.GetRequiredService<HistoryRuntime>().Degraded);
            var data = host.Runtime.Data!;
            await Eventually.TrueAsync(() => data.Live.CommittedSequence > 0, "live report");
            var entity = data.Catalog.Manifest.Entities[0];
            var key = new StreamKey(entity.ProviderId, entity.Id, data.Catalog.Manifest.Signals[0].Id);
            await Eventually.TrueAsync(() => data.Live.Query([key]).Single().Latest is not null, "live query");
        }
        finally
        {
            directory.Delete(true);
        }
    }

    [Fact]
    public async Task RuntimeWriteFailureLeavesLiveIngestionRunning()
    {
        var directory = Directory.CreateTempSubdirectory();
        try
        {
            var path = Path.Combine(directory.FullName, "fail.sqlite");
            await using var host = new ScriptedGatewayFactory(new(Fixtures.Catalog()), new()
            {
                ["History:Enabled"] = "true",
                ["History:Path"] = path,
                ["History:BatchSize"] = "1",
                ["History:MaxAttempts"] = "1"
            });
            await host.WaitUntilReadyAsync();
            var history = host.Services.GetRequiredService<HistoryRuntime>();
            File.Move(path, Path.Combine(directory.FullName, "offline.sqlite"));
            host.Provider.Emit(Fixtures.Report("valid-unit-a-1"));
            await Eventually.TrueAsync(() => history.Degraded, "recording failure");
            host.Provider.Emit(Fixtures.Report("valid-unit-a-null-reading"));
            await Eventually.TrueAsync(() => host.Runtime.Data!.Live.CommittedSequence == 2, "continued admission");
            Assert.True(history.Recorder!.Status.Failures > 0);
        }
        finally
        {
            directory.Delete(true);
        }
    }

    [Fact]
    public async Task StopFlushesAdmittedReports()
    {
        var token = TestContext.Current.CancellationToken;
        var directory = Directory.CreateTempSubdirectory();
        try
        {
            var path = Path.Combine(directory.FullName, "history.sqlite");
            await using var host = new RecordingHost(path);
            await host.WaitUntilReadyAsync();
            var data = host.Runtime.Data!;
            await Eventually.TrueAsync(() => data.Live.CommittedSequence > 0, "first report");
            await host.DisposeAsync();
            using var store = new SqliteHistoryStore(path);
            var end = await store.GetPositionAsync(token);
            var page = await store.ReadRestorationAsync(new(null, end), token);
            Assert.Equal(data.Live.CommittedSequence, page.Items.Length);
        }
        finally
        {
            directory.Delete(true);
        }
    }

    [Fact]
    public async Task ValidationRejectsInvalidHistoryWithoutOpeningStorage()
    {
        var path = Path.Combine(Path.GetTempPath(), Path.GetRandomFileName());
        using var output = new StringWriter(System.Globalization.CultureInfo.InvariantCulture);
        var result = await ConfigValidation.RunAsync(["--validate-config", "--History:Path=" + path, "--History:Capacity=0"], output);
        Assert.False(File.Exists(path));
        Assert.Equal(1, result);
        Assert.Contains("History:Capacity", output.ToString(), StringComparison.Ordinal);
    }
}
