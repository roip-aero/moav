using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.SignalR.Client;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Time.Testing;
using Moav.Contracts.Identity;
using Moav.Contracts.Requests;
using Moav.Contracts.Serialization;
using Moav.Contracts.Subscriptions;
using Moav.Gateway.Composition;
using Moav.Gateway.Tests.Requests.Hosting;
using Moav.Provider.Abstractions;

namespace Moav.Gateway.Tests.Telemetry;

/// <summary>Payloads never reach diagnostics, and repeated identical failures are logged at a bounded rate.</summary>
[Collection<IsolatedTelemetry>]
public sealed class RedactionTests
{
    private const string Sentinel = "SENTINEL-5c1d-synthetic";

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Fact]
    public async Task A_sentinel_in_report_data_reaches_no_log_span_or_metric_label()
    {
        using var diagnostics = new Diagnostics();
        var clock = new FakeTimeProvider(Synthetic.Start);
        var provider = new ScriptedProvider(CatalogWithNote());
        await using var host = Host(provider, clock, diagnostics.Logs);
        await host.WaitUntilReadyAsync();
        var live = host.Runtime.Data!.Live;
        await using var connection = host.CreateHubConnection();
        var events = new HubRecorder(connection);
        await connection.StartAsync(Token);
        await connection.InvokeAsync<SubscriptionAck>(HubNames.SubscribeSignals, new SubscribeSignalsRequest("notes",
            [new StreamKey("demo.uav-a", "unit-a", "a.note")], DeliveryMode.EveryObservation, IncludeSnapshot: false), Token);

        // Accepted, delivered, queried; then rejected for its value and for an unknown property.
        provider.Emit(Synthetic.Report("ok", 1, data => data["note"] = Sentinel));
        await Synthetic.AdvanceUntilAsync(clock, () => live.CommittedSequence == 1, "admission");
        await Synthetic.AdvanceUntilAsync(clock, () => diagnostics.Metrics.Sum("moav.gateway.delivery.batches") > 0, "batch");
        provider.Emit(Synthetic.Report("bad-value", 2, data => data["phase"] = Sentinel));
        provider.Emit(Synthetic.Report("bad-property", 3, data => data[Sentinel] = Sentinel));
        await Synthetic.AdvanceUntilAsync(clock,
            () => diagnostics.Metrics.Sum("moav.ingestion.reports", ("moav.outcome", "rejected")) == 2, "rejections");

        // A transport failure whose message quotes the payload.
        host.Dispatcher.SendHookForTests = (name, _) => name == HubNames.SignalBatch
            ? Task.FromException(new InvalidOperationException(Sentinel))
            : Task.CompletedTask;
        provider.Emit(Synthetic.Report("failing", 4, data => data["note"] = Sentinel));
        await Synthetic.AdvanceUntilAsync(clock,
            () => diagnostics.Logs.Entries.Any(e => e.Message.StartsWith("Subscription delivery failed", StringComparison.Ordinal)),
            "delivery failure");

        diagnostics.AssertNowhere(Sentinel);
    }

    [Fact]
    public async Task A_sentinel_in_operation_input_reaches_no_log_span_or_metric_label()
    {
        using var diagnostics = new Diagnostics();
        using var directory = new LedgerDirectory();
        var catalog = directory.CatalogWithTelemetry();
        var document = JsonNode.Parse(await File.ReadAllTextAsync(catalog, Token))!;
        var schema = document["schemas"]!.AsArray().Single(s => (string)s!["schemaId"]! == "a.empty")!["schema"]!;
        schema["properties"] = new JsonObject { ["note"] = new JsonObject { ["type"] = "string" } };
        await File.WriteAllTextAsync(catalog, document.ToJsonString(), Token);
        var executor = new ThrowingExecutor();
        await using var host = new TelemetryHost(new()
        {
            ["Requests:Path"] = directory.LedgerPath,
            ["Provider:CatalogPath"] = catalog,
            ["Provider:IntervalMs"] = "3600000",
            ["Logging:LogLevel:Default"] = "Trace",
        })
        {
            Services_ = services =>
            {
                services.AddSingleton<ILoggerProvider>(diagnostics.Logs);
                services.AddSingleton<IProviderFactory>(new ExecutorFactory(executor));
            },
        };
        await host.WaitUntilReadyAsync();
        using var client = host.CreateClient();
        var input = new JsonObject { ["note"] = Sentinel }.ToJsonString();

        var accepted = await RequestHostFactory.SubmitAsync(client, RequestHostFactory.Submission("ok", input: input));
        await RequestHostFactory.UntilStatusAsync(client, accepted, "failed");
        Assert.Contains(Sentinel, executor.Received, StringComparison.Ordinal);
        using (var rejected = await RequestHostFactory.PostAsync(client,
            RequestHostFactory.Submission("bad", input: new JsonObject { ["other"] = Sentinel }.ToJsonString())))
        {
            Assert.False(rejected.IsSuccessStatusCode);
        }

        using (var malformed = await client.PostAsync(RequestHostFactory.Route("requests"),
            new StringContent("{\"input\":" + Sentinel, System.Text.Encoding.UTF8, "application/json"), Token))
        {
            Assert.Equal(HttpStatusCode.BadRequest, malformed.StatusCode);
        }

        diagnostics.AssertNowhere(Sentinel);
    }

    [Fact]
    public async Task Repeated_identical_failures_are_logged_once_a_minute()
    {
        using var diagnostics = new Diagnostics();
        var clock = new FakeTimeProvider(Synthetic.Start);
        var provider = new ScriptedProvider(Fixtures.Catalog());
        await using var host = Host(provider, clock, diagnostics.Logs);
        await host.WaitUntilReadyAsync();
        var rejected = 0;

        async Task RejectAsync()
        {
            provider.Emit(Synthetic.Report("bad" + rejected, 1, data => data["phase"] = "not-a-phase"));
            rejected++;
            await Eventually.TrueAsync(
                () => diagnostics.Metrics.Sum("moav.ingestion.reports", ("moav.outcome", "rejected")) == rejected, "rejection");
        }

        int Warnings() => diagnostics.Logs.Entries.Count(e => e.Message.StartsWith("Report rejected", StringComparison.Ordinal));

        await RejectAsync();
        await RejectAsync();
        clock.Advance(TimeSpan.FromSeconds(59));
        await RejectAsync();
        Assert.Equal(1, Warnings());

        clock.Advance(TimeSpan.FromSeconds(1));
        await RejectAsync();
        Assert.Equal(2, Warnings());
    }

    private static TelemetryHost Host(ScriptedProvider provider, FakeTimeProvider clock, LogRecorder logs) =>
        new(new() { ["History:Enabled"] = "true", ["Logging:LogLevel:Default"] = "Trace" })
        {
            Scripted = provider,
            Clock = clock,
            Services_ = services => services.AddSingleton<ILoggerProvider>(logs),
        };

    // The fixture catalog plus one free-text measurement, so payload text travels the whole pipeline.
    private static ProviderCatalog CatalogWithNote()
    {
        var catalog = JsonNode.Parse(File.ReadAllText(Path.Combine(Fixtures.Root, "catalog.json")))!;
        catalog["schemas"]![0]!["schema"]!["properties"]!["note"] = new JsonObject { ["type"] = "string" };
        var signal = catalog["signals"]![0]!.DeepClone().AsObject();
        signal["id"] = "a.note";
        signal["valuePath"] = "/note";
        signal["valueType"] = "string";
        signal.Remove("unit");
        signal.Remove("expectedRange");
        catalog["signals"]!.AsArray().Add(signal);
        return catalog.Deserialize<ProviderCatalog>(MoavJson.Options)!;
    }

    /// <summary>Everything a test run can observe: logs, spans and metrics.</summary>
    private sealed class Diagnostics : IDisposable
    {
        private readonly ActivityListener listener;
        private readonly ConcurrentQueue<Activity> spans = new();

        public Diagnostics()
        {
            listener = new ActivityListener
            {
                ShouldListenTo = _ => true,
                Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllDataAndRecorded,
                ActivityStopped = spans.Enqueue,
            };
            ActivitySource.AddActivityListener(listener);
        }

        public LogRecorder Logs { get; } = new();

        public MeasurementRecorder Metrics { get; } = new();

        public void AssertNowhere(string sentinel)
        {
            Metrics.Observe();
            Assert.NotEmpty(Logs.Entries);
            Assert.NotEmpty(spans);
            Assert.NotEmpty(Metrics.All);
            Assert.All(Logs.Entries, entry => Assert.DoesNotContain(sentinel, entry.Everything, StringComparison.Ordinal));
            foreach (var span in spans)
            {
                var text = string.Join(' ', [span.DisplayName, span.StatusDescription,
                    .. span.TagObjects.Select(t => $"{t.Key}={t.Value}"),
                    .. span.Baggage.Select(t => $"{t.Key}={t.Value}"),
                    .. span.Events.SelectMany(e => e.Tags.Select(t => $"{e.Name} {t.Key}={t.Value}"))]);
                Assert.DoesNotContain(sentinel, text, StringComparison.Ordinal);
            }

            Assert.All(Metrics.All.SelectMany(m => m.Tags), tag =>
                Assert.DoesNotContain(sentinel, $"{tag.Key}={tag.Value}", StringComparison.Ordinal));
        }

        public void Dispose()
        {
            listener.Dispose();
            Metrics.Dispose();
            Logs.Dispose();
        }
    }

    private sealed class ThrowingExecutor : IOperationExecutor
    {
        public string Received { get; private set; } = string.Empty;

        public Task<OperationResult> ExecuteAsync(
            OperationInvocation invocation, IProgress<RequestProgress> progress, CancellationToken cancellationToken)
        {
            Received = invocation.Input.GetRawText();
            throw new InvalidOperationException(Received);
        }
    }

    private sealed class ExecutorFactory(IOperationExecutor executor) : IProviderFactory
    {
        public ComposedProvider? Create(ProviderOptions options, TimeProvider time) =>
            ProviderComposition.Create(options, time)! with { Operations = executor };
    }
}
