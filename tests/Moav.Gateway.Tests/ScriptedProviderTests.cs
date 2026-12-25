using System.Diagnostics;
using System.Net;
using System.Text.Json;
using Microsoft.AspNetCore.SignalR.Client;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Moav.Application.Catalog;
using Moav.Contracts.Identity;
using Moav.Contracts.Observations;
using Moav.Contracts.Serialization;
using Moav.Contracts.Subscriptions;
using Moav.Provider.Abstractions;

namespace Moav.Gateway.Tests;

/// <summary>Runs alone: its shutdown bounds are wall-clock measurements, which parallel hosts would distort.</summary>
[CollectionDefinition(Name, DisableParallelization = true)]
public sealed class ShutdownTimingGroup
{
    public const string Name = "Shutdown timing";
}

/// <summary>Gateway behaviour driven by a scripted provider: exact inputs, independent expectations, deterministic loss.</summary>
[Collection(ShutdownTimingGroup.Name)]
public sealed class ScriptedProviderTests
{
    private const string ProviderA = "demo.uav-a";
    private static readonly string[] Signals = ["a.level", "a.reading-x", "a.available", "a.phase"];

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Hub_observations_equal_the_fixture_extractions_of_the_provider_report()
    {
        await using var factory = new ScriptedGatewayFactory(new ScriptedProvider(Fixtures.Catalog()));
        await factory.WaitUntilReadyAsync();
        await using var connection = factory.CreateHubConnection();
        var recorder = new HubRecorder(connection);
        await connection.StartAsync(Ct);
        var streams = Signals.Select(id => new StreamKey(ProviderA, "unit-a", id)).ToList();
        Assert.True((await SubscribeAsync(connection, new SubscribeSignalsRequest("x", streams, DeliveryMode.EveryObservation, IncludeSnapshot: false))).Accepted);
        await recorder.NextAsync<SubscriptionAck>("x");

        factory.Provider.Emit(Fixtures.Report("valid-unit-a-1"));

        var delivered = new List<SignalObservation>();
        while (delivered.Count < Signals.Length)
        {
            delivered.AddRange((await recorder.NextAsync<SignalBatch>("x")).Observations);
        }

        // Expectations come from the fixture files only: the raw provider report and the expected extractions.
        using var raw = JsonDocument.Parse(Fixtures.ReportText("valid-unit-a-1"));
        using var extractions = Fixtures.Extractions();
        var expected = extractions.RootElement.GetProperty("valid").GetProperty("valid-unit-a-1").EnumerateArray().ToList();
        Assert.Equal(expected.Count, delivered.Count);
        foreach (var item in expected)
        {
            var signalId = item.GetProperty("signalId").GetString();
            var observation = Assert.Single(delivered, o => o.SignalId == signalId);
            Assert.Equal(raw.RootElement.GetProperty("providerId").GetString(), observation.ProviderId);
            Assert.Equal(raw.RootElement.GetProperty("entityId").GetString(), observation.EntityId);
            Assert.Equal(raw.RootElement.GetProperty("sourceTimestamp").GetString(), UtcTimestamp.ToWire(observation.SourceTimestamp!.Value));
            Assert.Equal(item.GetProperty("availability").GetString(), JsonSerializer.Serialize(observation.Availability, MoavJson.Options).Trim('"'));
            Assert.True(JsonElement.DeepEquals(item.GetProperty("value"), observation.Value!.Value), $"{signalId}: {observation.Value}");
        }
    }

    [Fact]
    public async Task Invalid_catalog_keeps_the_host_running_but_not_ready()
    {
        var catalog = Fixtures.Catalog();
        var level = catalog.Signals.Single(s => s.Id == "a.level");
        var broken = catalog with { Signals = [.. catalog.Signals.Where(s => s.Id != "a.level"), level with { ValuePath = "/sampleLevel/deeper" }] };
        await using var factory = new ScriptedGatewayFactory(new ScriptedProvider(broken));
        using var client = factory.CreateClient();

        await Eventually.TrueAsync(async () =>
        {
            using var response = await client.GetAsync(new Uri("/health/ready", UriKind.Relative), Ct);
            using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync(Ct));
            var provider = body.RootElement.GetProperty("entries").GetProperty("provider");
            return response.StatusCode == HttpStatusCode.ServiceUnavailable && provider.GetProperty("description").GetString() == "catalog invalid";
        }, "readiness to report an invalid catalog", ProviderGatewayFactory.StartupGuard);

        using var live = await client.GetAsync(new Uri("/health/live", UriKind.Relative), Ct);
        Assert.Equal(HttpStatusCode.OK, live.StatusCode);
        Assert.False(factory.Provider.Started, "an invalid catalog must never start production");
        Assert.Null(factory.Runtime.Data);
    }

    [Fact]
    public async Task Overflow_before_the_first_batch_sends_a_gap_and_closes_the_subscription()
    {
        await using var factory = new ScriptedGatewayFactory(new ScriptedProvider(Fixtures.Catalog()), new() { ["Ingestion:SubscriptionQueueCapacity"] = "2" });
        await factory.WaitUntilReadyAsync();
        await using var connection = factory.CreateHubConnection();
        var recorder = new HubRecorder(connection);
        await connection.StartAsync(Ct);
        var streams = Signals.Select(id => new StreamKey(ProviderA, "unit-a", id)).ToList();
        await SubscribeAsync(connection, new SubscribeSignalsRequest("g", streams, DeliveryMode.EveryObservation));
        await recorder.NextAsync<SubscriptionAck>("g");
        await recorder.NextAsync<SnapshotChunk>("g");
        await recorder.NextAsync<SnapshotComplete>("g");

        // One report yields four observations for a queue of two: two overflow, and the two retained ones are not
        // delivered after a loss either, so all four are reported lost before anything was delivered.
        factory.Provider.Emit(Fixtures.Report("valid-unit-a-1"));

        var gap = await recorder.NextAsync<DeliveryGap>("g");
        Assert.Equal(0, gap.AfterBatchSequence);
        Assert.Equal(4, gap.Lost);
        Assert.Equal("queueOverflow", gap.Reason);
        Assert.True(gap.Closed);
        await AssertClosedAsync(factory, connection, recorder, "g");
    }

    [Fact]
    public async Task Overflow_after_a_batch_reports_the_last_delivered_batch()
    {
        await using var factory = new ScriptedGatewayFactory(new ScriptedProvider(Fixtures.Catalog()), new() { ["Ingestion:SubscriptionQueueCapacity"] = "2" });
        await factory.WaitUntilReadyAsync();
        await using var connection = factory.CreateHubConnection();
        var recorder = new HubRecorder(connection);
        await connection.StartAsync(Ct);
        StreamKey[] streams = [new(ProviderA, "unit-a", "a.level"), new(ProviderA, "unit-a2", "a.level"), new(ProviderA, "unit-a2", "a.reading-x"), new(ProviderA, "unit-a2", "a.phase")];
        await SubscribeAsync(connection, new SubscribeSignalsRequest("g", streams, DeliveryMode.EveryObservation, IncludeSnapshot: false));
        await recorder.NextAsync<SubscriptionAck>("g");

        factory.Provider.Emit(Fixtures.Report("valid-unit-a-1"));
        Assert.Single((await recorder.NextAsync<SignalBatch>("g")).Observations);

        // Three observations of one unit-a2 report for a queue of two.
        factory.Provider.Emit(Fixtures.Report("valid-unit-a2-1"));

        var gap = await recorder.NextAsync<DeliveryGap>("g");
        Assert.Equal(1, gap.AfterBatchSequence);
        Assert.Equal(3, gap.Lost);
        Assert.True(gap.Closed);
        await AssertClosedAsync(factory, connection, recorder, "g");
    }

    [Fact]
    public async Task Shutdown_releases_provider_while_catalog_compilation_is_still_running()
    {
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var finished = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var resume = new ManualResetEventSlim();
        var provider = new ScriptedProvider(Fixtures.Catalog());
        await using var factory = new ScriptedGatewayFactory(provider);
        await using var host = factory.WithWebHostBuilder(builder => builder.ConfigureTestServices(services =>
            services.AddSingleton<Func<ProviderCatalog, string, int, CompiledCatalog>>((_, _, _) =>
            {
                entered.SetResult();
                resume.Wait(Ct);
                finished.SetResult();
                throw new InvalidOperationException("Synthetic late compiler failure");
            })));
        _ = host.Server;
        await entered.Task.WaitAsync(ProviderGatewayFactory.HangGuard, Ct);
        try
        {
            await host.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(3), Ct);
            Assert.True(provider.Released);
            Assert.False(provider.Started);
        }
        finally
        {
            resume.Set();
            await finished.Task.WaitAsync(ProviderGatewayFactory.HangGuard, Ct);
        }
    }

    [Fact]
    public async Task Immediate_start_then_stop_completes_far_below_the_shutdown_deadline()
    {
        for (var i = 0; i < 3; i++)
        {
            var provider = new ScriptedProvider(Fixtures.Catalog());
            var factory = new ScriptedGatewayFactory(provider);
            _ = factory.Server;
            var stopwatch = Stopwatch.StartNew();
            await factory.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(15), Ct);
            Assert.True(stopwatch.Elapsed < TimeSpan.FromSeconds(3), $"Shutdown took {stopwatch.Elapsed}.");
        }
    }

    [Fact]
    public async Task Stop_right_after_readiness_completes_far_below_the_shutdown_deadline()
    {
        for (var i = 0; i < 3; i++)
        {
            await using var synthetic = new ProviderGatewayFactory();
            await synthetic.WaitUntilReadyAsync();
            var runtime = synthetic.Runtime;
            var stopwatch = Stopwatch.StartNew();
            await synthetic.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(15), Ct);
            Assert.True(stopwatch.Elapsed < TimeSpan.FromSeconds(3), $"Shutdown took {stopwatch.Elapsed}.");
            Assert.True(runtime.ProviderReleased);
        }
    }

    private static async Task AssertClosedAsync(ScriptedGatewayFactory factory, HubConnection connection, HubRecorder recorder, string subscriptionId)
    {
        var live = factory.Runtime.Data!.Live;
        await Eventually.TrueAsync(
            () => live.SubscriptionCount == 0 && live.InterestedStreamCount == 0 && factory.Dispatcher.ActiveDeliveryLoops == 0,
            "the overflowed subscription to be released");
        Assert.False(await connection.InvokeAsync<bool>(HubNames.Unsubscribe, subscriptionId, Ct));

        // Nothing follows the closing gap.
        var report = Fixtures.Report("valid-unit-a-1");
        var accepted = factory.Runtime.Data!.Processor.Counters.Accepted;
        factory.Provider.Emit(new IncomingReport(report.ProviderId, report.EntityId, report.ReportId, report.SchemaVersion, report.Data,
            report.SourceTimestamp?.AddSeconds(10), report.SourceSessionId, "after-gap"));
        await Eventually.TrueAsync(() => factory.Runtime.Data!.Processor.Counters.Accepted > accepted, "the next report to be processed");
        await Task.Delay(TimeSpan.FromMilliseconds(100), Ct);
        Assert.False(recorder.HasPending(subscriptionId));
    }

    private static Task<SubscriptionAck> SubscribeAsync(HubConnection connection, SubscribeSignalsRequest request) =>
        connection.InvokeAsync<SubscriptionAck>(HubNames.SubscribeSignals, request, Ct).WaitAsync(ProviderGatewayFactory.HangGuard, Ct);
}
