using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.SignalR.Client;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;
using Moav.Application;
using Moav.Application.History.Maintenance;
using Moav.Application.Ingestion;
using Moav.Application.Requests.Abstractions;
using Moav.Contracts.Identity;
using Moav.Contracts.Requests;
using Moav.Contracts.Subscriptions;
using Moav.Gateway.Diagnostics;
using Moav.Gateway.Runtime;
using Moav.Provider.Abstractions;

namespace Moav.Gateway.Tests.Telemetry;

/// <summary>
/// One scenario through the running gateway drives every instrument (operations.md "Evidence and degradation"); each row
/// of the table then asserts that its instrument recorded something under that exact name.
/// </summary>
[Collection<IsolatedTelemetry>]
public sealed class InstrumentTableTests(InstrumentScenario scenario) : IClassFixture<InstrumentScenario>
{
    private const string Ingestion = "Moav.Ingestion";
    private const string Gateway = "Moav.Gateway";
    private const string Requests = "Moav.Gateway.Requests";

    private static readonly HashSet<string> ProviderValues = ["demo.uav-a", "unknown"];

    private static readonly Dictionary<string, Func<string, bool>> AllowedTags = new(StringComparer.Ordinal)
    {
        ["moav.provider"] = ProviderValues.Contains,
        ["moav.outcome"] = v => v is "accepted" or "rejected",
        ["moav.reason"] = v => v is "queueOverflow" or "slowConsumer" or "oversizedObservation" or "revisionReplaced"
            || typeof(IngestionCodes).GetFields().Any(f => (string?)f.GetRawConstantValue() == v),
        ["moav.activity"] = v => v is "active" or "paused" or "silent" or "degraded" or "unavailable",
        ["moav.query"] = v => v is "signals" or "reports" or "export" or "parent" or "recovery" or "availability",
        ["moav.database"] = v => v is "history" or "requests",
        ["status"] = v => Enum.TryParse<RequestStatus>(v, out _) || (int.TryParse(v, out var code) && code is >= 400 and < 600),
    };

    public static TheoryData<string, string> Instruments => new()
    {
        { Ingestion, "moav.ingestion.received" },
        { Ingestion, "moav.ingestion.reports" },
        { Ingestion, "moav.ingestion.extracted" },
        { Ingestion, "moav.ingestion.duplicates" },
        { Ingestion, "moav.ingestion.out_of_order" },
        { Ingestion, "moav.ingestion.lost" },
        { Ingestion, "moav.ingestion.queue.depth" },
        { Ingestion, "moav.ingestion.queue.wait" },
        { Ingestion, "moav.ingestion.queue.producer_waits" },
        { Ingestion, "moav.subscription.queue.overflow" },
        { Ingestion, "moav.subscription.queue.shutdown" },
        { Ingestion, "moav.subscription.queue.discarded" },
        { Gateway, "moav.gateway.hub.connections" },
        { Gateway, "moav.gateway.subscriptions" },
        { Gateway, "moav.gateway.delivery.batches" },
        { Gateway, "moav.gateway.delivery.latency" },
        { Gateway, "moav.gateway.delivery.lost" },
        { Gateway, "moav.gateway.delivery.gaps" },
        { Gateway, "moav.gateway.delivery.slow_consumers" },
        { Gateway, "moav.gateway.source.transitions" },
        { Gateway, "moav.gateway.source.state" },
        { Gateway, "moav.gateway.source.gaps" },
        { Gateway, "moav.gateway.source.suppressed" },
        { Gateway, "moav.gateway.database.size" },
        { Gateway, "moav.history.lag" },
        { Gateway, "moav.history.queue.depth" },
        { Gateway, "moav.history.lost" },
        { Gateway, "moav.history.batch.duration" },
        { Gateway, "moav.history.retention.duration" },
        { Gateway, "moav.history.query.duration" },
        { Requests, "moav.gateway.requests.accepted" },
        { Requests, "moav.gateway.requests.rejected" },
        { Requests, "moav.gateway.requests.duration" },
        { Requests, "moav.gateway.requests.timed_out" },
        { Requests, "moav.gateway.requests.indeterminate" },
    };

    [Theory]
    [MemberData(nameof(Instruments))]
    public void Instrument_is_published_under_its_name_and_records(string meter, string name) =>
        Assert.True(scenario.Recorder.Saw(meter, name), $"{meter}/{name} recorded nothing.");

    [Fact]
    public void Every_published_instrument_is_in_the_table()
    {
        var table = Instruments.Select(row => (row.Data.Item1, row.Data.Item2)).ToHashSet();
        Assert.All(scenario.Recorder.All.Select(m => (m.Meter, m.Name)).Distinct(), seen => Assert.Contains(seen, table));
    }

    [Fact]
    public void Every_label_comes_from_the_fixed_allowlist()
    {
        foreach (var measurement in scenario.Recorder.All)
        {
            foreach (var (key, value) in measurement.Tags)
            {
                Assert.True(AllowedTags.TryGetValue(key, out var allowed), $"{measurement.Name}: label {key}");
                Assert.True(allowed(Convert.ToString(value, System.Globalization.CultureInfo.InvariantCulture)!),
                    $"{measurement.Name}: {key}={value}");
            }
        }
    }

    [Fact]
    public void Source_gaps_are_counted_apart_from_gateway_loss()
    {
        // The scenario interrupts the source once (paused to silent); pausing and degrading are not gaps.
        Assert.Equal(1, scenario.Recorder.Sum("moav.gateway.source.gaps"));
        Assert.Equal(scenario.LostAfterDelivery, scenario.Recorder.Sum("moav.gateway.delivery.lost"));
        Assert.Equal(scenario.LostBeforeSourceInterruption, scenario.LostAfterSourceInterruption);
    }
}

/// <summary>Runs the scenario once for the whole table.</summary>
public sealed class InstrumentScenario : IAsyncLifetime
{
    internal MeasurementRecorder Recorder { get; private set; } = null!;

    internal double LostBeforeSourceInterruption { get; private set; }

    internal double LostAfterSourceInterruption { get; private set; }

    internal double LostAfterDelivery { get; private set; }

    public async ValueTask InitializeAsync()
    {
        var token = TestContext.Current.CancellationToken;
        Recorder = new MeasurementRecorder();
        var clock = new FakeTimeProvider(Synthetic.Start);
        var provider = new ScriptedProvider(Fixtures.Catalog());
        await using var host = new TelemetryHost(new()
        {
            ["History:Enabled"] = "true",
            ["Ingestion:SubscriptionQueueCapacity"] = "2",
        })
        { Scripted = provider, Clock = clock };
        await host.WaitUntilReadyAsync();
        using var client = host.CreateClient();
        var live = host.Runtime.Data!.Live;

        async Task EmitAsync(IncomingReport report)
        {
            var before = live.CommittedSequence;
            provider.Emit(report);
            await Synthetic.AdvanceUntilAsync(clock, () => live.CommittedSequence > before, "admission");
        }

        await using var connection = host.CreateHubConnection();
        var events = new HubRecorder(connection);
        await connection.StartAsync(token);
        var streams = new[] { new StreamKey("demo.uav-a", "unit-a", "a.level") };

        // Intake, extraction, duplicate, late arrival and rejection.
        await EmitAsync(Synthetic.Report("first", 10));
        await EmitAsync(Synthetic.Report("first", 10));
        await EmitAsync(Synthetic.Report("late", 1));
        provider.Emit(Synthetic.Report("invalid", 11, data => data["phase"] = "not-a-phase"));
        await Synthetic.AdvanceUntilAsync(clock, () => Recorder.Sum("moav.ingestion.reports", ("moav.outcome", "rejected")) > 0, "rejection");
        Recorder.Observe();

        // Delivery, then overflow of a subscriber queue while its send is held and the gap that causes. Subscribing only now
        // leaves the two-observation queue empty, so it cannot overflow before the send is held.
        await connection.InvokeAsync<SubscriptionAck>(HubNames.SubscribeSignals,
            new SubscribeSignalsRequest("slow", streams, DeliveryMode.EveryObservation, IncludeSnapshot: false), token);
        var held = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var entered = false;
        host.Dispatcher.SendHookForTests = (name, _) =>
        {
            if (name != HubNames.SignalBatch)
            {
                return Task.CompletedTask;
            }

            entered = true;
            return held.Task;
        };
        await EmitAsync(Synthetic.Report("o0", 20));
        await Synthetic.AdvanceUntilAsync(clock, () => entered, "held send");
        for (var i = 1; i <= 5; i++)
        {
            await EmitAsync(Synthetic.Report("o" + i, 20 + i));
        }

        held.SetResult();
        await Synthetic.AdvanceUntilAsync(clock,
            () => Recorder.Sum("moav.gateway.delivery.gaps", ("moav.reason", "queueOverflow")) > 0, "overflow gap");

        // A consumer that never accepts its batch.
        await connection.InvokeAsync<SubscriptionAck>(HubNames.SubscribeSignals,
            new SubscribeSignalsRequest("stuck", streams, DeliveryMode.EveryObservation, IncludeSnapshot: false), token);
        host.Dispatcher.SendHookForTests = (name, _) =>
            name == HubNames.SignalBatch ? new TaskCompletionSource().Task : Task.CompletedTask;
        await EmitAsync(Synthetic.Report("stuck", 30));
        await Synthetic.AdvanceUntilAsync(clock,
            () => Recorder.Sum("moav.gateway.delivery.gaps", ("moav.reason", "slowConsumer")) > 0, "slow consumer gap", stepMs: 500);
        host.Dispatcher.SendHookForTests = null;
        LostAfterDelivery = Recorder.Sum("moav.gateway.delivery.lost");

        // Source activity.
        LostBeforeSourceInterruption = Loss();
        provider.Change("demo.uav-a", SourceConnectivity.Connected, SourceActivity.Paused);
        provider.Change("demo.uav-a", SourceConnectivity.Connected, SourceActivity.Silent);
        provider.Change("demo.uav-a", SourceConnectivity.Degraded, SourceActivity.Degraded);
        provider.Change("demo.uav-a", SourceConnectivity.Connected, SourceActivity.Active);
        LostAfterSourceInterruption = Loss();
        Recorder.Observe();

        // History queries, retention and recording loss.
        using (var response = await client.GetAsync(new Uri("/api/v1/history/availability", UriKind.Relative), token))
        {
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        }

        await Synthetic.AdvanceUntilAsync(clock, () => Recorder.Sum("moav.history.batch.duration") >= 0 &&
            Recorder.Saw("Moav.Gateway", "moav.history.batch.duration"), "recorded batch", stepMs: 100);
        await host.Services.GetRequiredService<HistoryMaintenance>().CheckAsync(token);
        await host.Services.GetRequiredService<HistoryRuntime>().Recorder!.CompleteAsync(token);
        await EmitAsync(Synthetic.Report("unrecorded", 40));
        Recorder.Observe();

        // Requests: a real rejection, then every terminal outcome of the publisher.
        using (var rejected = await client.PostAsJsonAsync(new Uri("/api/v1/requests", UriKind.Relative),
            new { providerId = "demo.uav-a", operationId = "a.unknown", operationVersion = 1, idempotencyKey = "k", input = new { } }, token))
        {
            Assert.False(rejected.IsSuccessStatusCode);
        }

        var metrics = host.Services.GetRequiredService<RequestMetrics>();
        foreach (var status in new[] { RequestStatus.Accepted, RequestStatus.TimedOut, RequestStatus.Indeterminate })
        {
            var detail = new RequestDetail("req-1", "demo.uav-a", "a.synthetic", 1, status, 1, clock.GetUtcNow(), clock.GetUtcNow(),
                clock.GetUtcNow(), JsonSerializer.SerializeToElement(new { }));
            metrics.Committed(new StoredRequest(1, detail, null!, "fingerprint"),
                new RequestEvent("req-1", status == RequestStatus.Accepted ? 1 : 2, status, clock.GetUtcNow(), false));
        }

        // Channel loss and producer waits belong to the ingestion channel, which the gateway fills only with backpressure.
        var options = new IngestionOptions { ChannelCapacity = 1 };
        var lossy = IngestionChannel.Uncontrollable(options);
        var admitted = new AdmittedReport(Synthetic.Report("dropped"), clock.GetUtcNow());
        Assert.True(lossy.Writer.TryWrite(admitted));
        Assert.True(lossy.Writer.TryWrite(admitted));
        var full = new IngestionChannel(options);
        var pumping = ReportPump.RunAsync(new TwoReports(), full.Writer, clock, token);
        Assert.True(await full.Reader.WaitToReadAsync(token));
        Assert.True(full.Reader.TryRead(out _));
        await pumping;

        // A subscription that still holds observations when it is released.
        var key = streams[0];
        var pending = live.Subscribe("local", new SubscribeSignalsRequest("local", [key], DeliveryMode.EveryObservation)).Subscription!;
        await EmitAsync(Synthetic.Report("discarded", 50));
        pending.Seal();
        live.Unsubscribe(pending);
        Recorder.Observe();

        double Loss() => Recorder.Sum("moav.gateway.delivery.lost") + Recorder.Sum("moav.ingestion.lost");
    }

    public ValueTask DisposeAsync()
    {
        Recorder.Dispose();
        return ValueTask.CompletedTask;
    }

    private sealed class TwoReports : IReportSource
    {
        public async IAsyncEnumerable<IncomingReport> ReadAsync(
            [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken)
        {
            await Task.CompletedTask;
            yield return Synthetic.Report("one");
            yield return Synthetic.Report("two");
        }
    }
}
