using System.Collections.Concurrent;
using System.Globalization;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using Moav.Contracts.History;
using Moav.Contracts.Identity;
using Moav.Contracts.Quality;
using Moav.Contracts.Serialization;
using Moav.Contracts.Subscriptions;

namespace Moav.Client.Tests;

/// <summary>
/// The C# side of scripts/m4-parity.mjs, skipped without it. It runs the same steps as
/// packages/client/test/m4-parity.test.ts through the public SDK and writes what it observed; the runner compares.
/// </summary>
public sealed class M4ParityDriverTests : IDisposable
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;
    private static readonly StreamKey Level = new("demo.uav-a", "unit-a", "a.level");
    private static readonly StreamKey Other = new("demo.uav-a", "unit-a2", "a.level");
    private static readonly ReportKey Report = new("demo.uav-a", "unit-a", "a.overview");

    private readonly HttpClient control = new();
    private readonly JsonObject leaks = [];

    public void Dispose() => control.Dispose();

    [Fact]
    public async Task RunParityScenarios()
    {
        var address = Environment.GetEnvironmentVariable("MOAV_M4_CONTROL");
        Assert.SkipWhen(string.IsNullOrEmpty(address), "Run through scripts/m4-parity.mjs.");
        control.BaseAddress = new(address!.TrimEnd('/') + "/");
        control.Timeout = TimeSpan.FromSeconds(30);
        var dataset = JsonElement.Parse(await File.ReadAllTextAsync(Environment.GetEnvironmentVariable("MOAV_M4_DATASET")!, Ct));
        var result = new JsonObject
        {
            ["history"] = await HistoryAsync(dataset),
            ["delivery"] = new JsonObject
            {
                ["modes"] = await ModesAsync(),
                ["replacement"] = await ReplacementAsync(),
                ["gap"] = await GapAsync(),
                ["reconnect"] = await ReconnectAsync(),
                ["unusableCheckpoint"] = await UnusableCheckpointAsync(),
            },
            ["restart"] = await RestartAsync(),
            ["leaks"] = leaks,
        };
        await File.WriteAllTextAsync(Environment.GetEnvironmentVariable("MOAV_M4_OUT")!, result.ToJsonString(), Ct);
    }

    // ---- Control API of the gateway host -------------------------------------------------------------------------------

    private async Task<JsonNode> ControlAsync(string path, object? body = null)
    {
        using var response = await control.PostAsJsonAsync(new Uri(path, UriKind.Relative), body ?? new { }, Ct);
        response.EnsureSuccessStatusCode();
        return (await response.Content.ReadFromJsonAsync<JsonNode>(Ct))!;
    }

    private async Task<(string Id, Uri Url)> OpenAsync(string clock, bool history = false, int? queueCapacity = null)
    {
        var opened = await ControlAsync("open", new { clock, history, queueCapacity });
        return (opened["id"]!.ToString(), new(opened["url"]!.ToString()));
    }

    private Task EmitAsync(string id, string entity, params int[] levels) => ControlAsync(id + "/emit", new { entity, levels });

    private static CommunicationClient Client(Uri url) => new(new() { BaseAddress = url, ApplicationId = "m4-parity" });

    private static async Task UntilAsync(Func<bool> condition, string what, Func<Task>? step = null)
    {
        var deadline = DateTime.UtcNow.AddSeconds(20);
        while (!condition())
        {
            Assert.True(DateTime.UtcNow < deadline, "Timed out waiting for " + what);
            if (step is not null)
            {
                await step();
            }

            await Task.Delay(20, Ct);
        }
    }

    private async Task ReleasedAsync(string id, string scenario)
    {
        JsonNode stats = null!;
        var deadline = DateTime.UtcNow.AddSeconds(5);
        do
        {
            stats = await ControlAsync(id + "/stats");
            if (stats["subscriptions"]!.GetValue<int>() + stats["streams"]!.GetValue<int>() + stats["loops"]!.GetValue<int>() == 0)
            {
                break;
            }

            await Task.Delay(20, Ct);
        }
        while (DateTime.UtcNow < deadline);
        leaks[scenario] = new JsonObject
        {
            ["subscriptions"] = stats["subscriptions"]!.DeepClone(),
            ["streams"] = stats["streams"]!.DeepClone(),
            ["loops"] = stats["loops"]!.DeepClone(),
        };
    }

    private static JsonNode Wire<T>(T value) => JsonSerializer.SerializeToNode(value, MoavJson.Options)!;

    private static JsonArray Numbers(IEnumerable<int> values) => [.. values.Select(v => (JsonNode)v)];

    // ---- History queries and export ------------------------------------------------------------------------------------

    private async Task<JsonObject> HistoryAsync(JsonElement dataset)
    {
        var (id, url) = await OpenAsync("dataset", history: true);
        await using var client = Client(url);
        var start = dataset.GetProperty("base").GetDateTimeOffset();
        string At(int seconds) => start.AddSeconds(seconds).UtcDateTime.ToString("O", CultureInfo.InvariantCulture);
        var from = At(dataset.GetProperty("window").GetProperty("from").GetInt32());
        var to = At(dataset.GetProperty("window").GetProperty("to").GetInt32());
        var width = dataset.GetProperty("bucketWidthMs").GetInt32();
        SignalKey one = new("test.one", "a", "test.number"), two = new("test.two", "a", "test.number");
        var raw = new HistoryQuery<SignalKey>([one, two], from, to, IncludePrevious: true);

        async Task<JsonArray> PagesAsync(HistoryQuery<SignalKey> query)
        {
            var pages = new JsonArray();
            do
            {
                var page = await client.QuerySignalHistoryAsync(query, Ct);
                pages.Add(Wire(page));
                query = query with { Cursor = page.NextCursor };
                Assert.True(pages.Count <= 40, "Pagination does not end.");
            }
            while (query.Cursor is not null);
            return pages;
        }

        async Task<JsonArray> ReportPagesAsync(HistoryQuery<ReportKey> query)
        {
            var pages = new JsonArray();
            do
            {
                var page = await client.QueryReportHistoryAsync(query, Ct);
                pages.Add(Wire(page));
                query = query with { Cursor = page.NextCursor };
                Assert.True(pages.Count <= 40, "Pagination does not end.");
            }
            while (query.Cursor is not null);
            return pages;
        }

        var result = new JsonObject
        {
            ["source"] = await PagesAsync(raw),
            ["sourcePaged"] = await PagesAsync(raw with { Limit = 2 }),
            ["receivedPaged"] = await PagesAsync(raw with { TimeBasis = TimeBasis.Received, Limit = 1 }),
            ["effectivePaged"] = await PagesAsync(raw with { TimeBasis = TimeBasis.Effective, Limit = 3 }),
            ["excludeDuplicates"] = await PagesAsync(raw with { QualityPolicy = QualityPolicy.ExcludeDuplicates }),
            ["validMeasurements"] = await PagesAsync(raw with { QualityPolicy = QualityPolicy.ValidMeasurements }),
            ["requiredFlags"] = await PagesAsync(raw with { RequiredFlags = ObservationFlags.OutOfOrder }),
            ["excludedFlags"] = await PagesAsync(raw with { ExcludedFlags = ObservationFlags.Duplicate | ObservationFlags.OutsideExpectedRange }),
            ["reports"] = await ReportPagesAsync(new([new("test.one", "a", "test.packet"), new("test.two", "a", "test.packet")],
                from, to, TimeBasis.Received, IncludePrevious: true, Limit: 2)),
            ["buckets"] = await PagesAsync(raw with { Mode = QueryMode.NumericBuckets, BucketWidthMs = width, IncludePrevious = false }),
            ["validBuckets"] = await PagesAsync(raw with
            {
                Mode = QueryMode.NumericBuckets,
                BucketWidthMs = width,
                IncludePrevious = false,
                QualityPolicy = QualityPolicy.ValidMeasurements
            }),
            ["transitions"] = await PagesAsync(new([one with { SignalId = "test.flag" }, one with { SignalId = "test.mode" }],
                from, to, Mode: QueryMode.StateTransitions)),
            ["availability"] = Wire(await client.GetHistoryAvailabilityAsync(
                At(dataset.GetProperty("availability").GetProperty("from").GetInt32()),
                At(dataset.GetProperty("availability").GetProperty("to").GetInt32()), Ct)),
            ["parents"] = new JsonArray(
                Wire(await client.GetHistoryParentAsync("m4-ref-01", Ct)),
                Wire(await client.GetHistoryParentAsync("m4-ref-04", Ct))),
        };
        var export = new ExportRequest(ExportFormat.Csv, [one, two], from, to);
        foreach (var (name, request) in new (string, ExportRequest)[]
        {
            ("csv", export),
            ("csvFiltered", export with { ExcludedFlags = ObservationFlags.Duplicate }),
            ("zip", export with { Format = ExportFormat.Zip }),
        })
        {
            using var bytes = new MemoryStream();
            await client.ExportHistoryAsync(request, bytes, Ct);
            result[name] = Convert.ToBase64String(bytes.ToArray());
        }

        await ControlAsync(id + "/close");
        return result;
    }

    // ---- Live delivery -------------------------------------------------------------------------------------------------

    /// <summary>Levels and ingestion sequences one handle delivered, read in the background.</summary>
    private sealed class Delivered
    {
        private readonly ConcurrentQueue<(int Level, long Sequence)> items = new();

        public static Delivered From(ISignalSubscription handle)
        {
            var delivered = new Delivered();
            _ = Task.Run(async () =>
            {
                await foreach (var batch in handle.ReadAllAsync(Ct))
                {
                    foreach (var o in batch.Observations)
                    {
                        delivered.items.Enqueue((o.Value!.Value.GetInt32(), o.IngestionSequence));
                    }
                }
            }, Ct);
            return delivered;
        }

        public static Delivered From(IReportSubscription handle)
        {
            var delivered = new Delivered();
            _ = Task.Run(async () =>
            {
                await foreach (var batch in handle.ReadAllAsync(Ct))
                {
                    foreach (var o in batch.Observations)
                    {
                        delivered.items.Enqueue((o.Data.GetProperty("sampleLevel").GetInt32(), o.IngestionSequence));
                    }
                }
            }, Ct);
            return delivered;
        }

        public bool Saw(int level) => items.Any(i => i.Level == level);

        public JsonArray Levels => Numbers(items.Select(i => i.Level));

        public JsonArray Identities => [.. items.Select(i => (JsonNode)$"{i.Level}@{i.Sequence}")];
    }

    private static int? Snapshot(ISignalSubscription handle) => handle.Snapshot?.States.Single().Latest?.Value?.GetInt32();

    private static int? Snapshot(IReportSubscription handle) => handle.Snapshot?.States.Single().Latest?.Data.GetProperty("sampleLevel").GetInt32();

    private static SubscribeSignalsRequest Request(StreamKey stream, DeliveryMode mode = DeliveryMode.EveryObservation) =>
        new("", [stream], mode, mode == DeliveryMode.Latest ? 1000 : null);

    private async Task<JsonObject> ModesAsync()
    {
        var (id, url) = await OpenAsync("manual");
        await using var client = Client(url);
        await client.ConnectAsync(Ct);
        var handles = new List<(string Name, Delivered Delivered, IAsyncDisposable Handle)>();
        foreach (var mode in new[] { DeliveryMode.EveryObservation, DeliveryMode.OnChange, DeliveryMode.Latest })
        {
            var signal = await client.SubscribeSignalsAsync(Request(Level, mode), Ct);
            handles.Add(("signal." + Wire(mode), Delivered.From(signal), signal));
            var report = await client.SubscribeReportsAsync(
                new SubscribeReportsRequest("", [Report], mode, mode == DeliveryMode.Latest ? 1000 : null), Ct);
            handles.Add(("report." + Wire(mode), Delivered.From(report), report));
        }

        Task Advance() => ControlAsync(id + "/advance", new { milliseconds = 100 });
        await EmitAsync(id, "unit-a", 5, 5, 7, 7, 9);
        await UntilAsync(() => handles.All(h => h.Delivered.Saw(9)), "the first window", Advance);
        await EmitAsync(id, "unit-a", 100);
        await UntilAsync(() => handles.All(h => h.Delivered.Saw(100)), "the second window", Advance);

        var result = new JsonObject();
        foreach (var (name, delivered, handle) in handles)
        {
            result[name] = delivered.Identities;
            await handle.DisposeAsync();
        }

        await ReleasedAsync(id, "modes");
        await ControlAsync(id + "/close");
        return result;
    }

    private async Task<JsonObject> ReplacementAsync()
    {
        var (id, url) = await OpenAsync("manual");
        await using var client = Client(url);
        await client.ConnectAsync(Ct);
        var handle = await client.SubscribeSignalsAsync(Request(Level), Ct);
        var delivered = Delivered.From(handle);
        Task Advance() => ControlAsync(id + "/advance", new { milliseconds = 100 });
        await EmitAsync(id, "unit-a", 1);
        await EmitAsync(id, "unit-a2", 2);
        await UntilAsync(() => delivered.Saw(1), "the first selection", Advance);

        await handle.UpdateAsync(new UpdateSignalSubscriptionRequest(handle.SubscriptionId, [Other], DeliveryMode.EveryObservation), Ct);
        var snapshot = Snapshot(handle);
        await EmitAsync(id, "unit-a", 3);
        await EmitAsync(id, "unit-a2", 4);
        await UntilAsync(() => delivered.Saw(4), "the replacement", Advance);

        var rejected = await Assert.ThrowsAsync<MoavSubscriptionException>(() => handle.UpdateAsync(
            new UpdateSignalSubscriptionRequest(handle.SubscriptionId, [Other with { Id = "a.unknown" }], DeliveryMode.EveryObservation), Ct));
        await EmitAsync(id, "unit-a2", 5);
        await UntilAsync(() => delivered.Saw(5), "delivery after the rejected update", Advance);

        var result = new JsonObject
        {
            ["delivered"] = delivered.Identities,
            ["replacementSnapshot"] = snapshot,
            ["rejection"] = rejected.Code,
            ["revision"] = handle.Ack.Revision,
        };
        await handle.DisposeAsync();
        await ReleasedAsync(id, "replacement");
        await ControlAsync(id + "/close");
        return result;
    }

    private async Task<JsonObject> GapAsync()
    {
        var (id, url) = await OpenAsync("manual", queueCapacity: 4);
        await using var client = Client(url);
        await client.ConnectAsync(Ct);
        var handle = await client.SubscribeSignalsAsync(Request(Level), Ct);
        var delivered = Delivered.From(handle);
        await EmitAsync(id, "unit-a", 1, 2, 3, 4, 5, 6);
        await UntilAsync(() => handle.Status == SubscriptionStatus.Faulted, "the delivery gap",
            () => ControlAsync(id + "/advance", new { milliseconds = 100 }));
        var gap = handle.LastDeliveryGap!;
        await ReleasedAsync(id, "gap");
        var again = await client.SubscribeSignalsAsync(Request(Level), Ct);
        var result = new JsonObject
        {
            ["state"] = "faulted",
            ["lost"] = gap.Lost.ToString(CultureInfo.InvariantCulture),
            ["reason"] = gap.Reason,
            ["closed"] = gap.Closed,
            ["delivered"] = delivered.Identities,
            ["resubscribedSnapshot"] = Snapshot(again),
        };
        await again.DisposeAsync();
        await ReleasedAsync(id, "gapResubscribe");
        await ControlAsync(id + "/close");
        return result;
    }

    private static SignalSubscriptionOptions Recovering(RecoveryMode mode, HistoryPosition? after = null) => new()
    {
        Delivery = DeliveryMode.EveryObservation,
        Recovery = new(mode, TimeSpan.FromSeconds(30), Checkpoint: after)
    };

    private async Task<JsonObject> ReconnectAsync()
    {
        var (id, url) = await OpenAsync("real", history: true);
        await using var client = Client(url);
        await client.ConnectAsync(Ct);
        var snapshot = await client.SubscribeSignalsAsync([Level], Recovering(RecoveryMode.Snapshot), Ct);
        var liveOnly = await client.SubscribeSignalsAsync([Level], Recovering(RecoveryMode.LiveOnly), Ct);
        var backfill = await client.SubscribeSignalsAsync([Level], Recovering(RecoveryMode.HistoricalBackfill), Ct);
        var reports = await client.SubscribeReportsAsync(new SubscribeReportsRequest("", [Report]),
            new RecoveryOptions(RecoveryMode.HistoricalBackfill, TimeSpan.FromSeconds(30)), Ct);
        Delivered[] all = [Delivered.From(snapshot), Delivered.From(liveOnly), Delivered.From(backfill), Delivered.From(reports)];
        await EmitAsync(id, "unit-a", 1, 2);
        await UntilAsync(() => all.All(d => d.Saw(2)), "delivery before the outage");

        await ControlAsync(id + "/disconnect");
        await EmitAsync(id, "unit-a", 3, 4);
        await ControlAsync(id + "/reconnect");
        await UntilAsync(() => backfill.LastRecovery is not null && reports.LastRecovery is not null &&
            Snapshot(snapshot) == 4 && snapshot.Status == SubscriptionStatus.Live && liveOnly.Status == SubscriptionStatus.Live,
            "restoration");
        await EmitAsync(id, "unit-a", 5);
        await UntilAsync(() => all.All(d => d.Saw(5)), "delivery after the outage");

        var result = new JsonObject
        {
            ["snapshot"] = new JsonObject { ["delivered"] = all[0].Levels, ["snapshot"] = Snapshot(snapshot) },
            ["liveOnly"] = new JsonObject { ["delivered"] = all[1].Levels },
            ["historicalBackfill"] = new JsonObject
            {
                ["delivered"] = all[2].Levels,
                ["snapshot"] = Snapshot(backfill),
                ["complete"] = backfill.LastRecovery!.Complete
            },
            ["reportBackfill"] = new JsonObject
            {
                ["delivered"] = all[3].Levels,
                ["snapshot"] = Snapshot(reports),
                ["complete"] = reports.LastRecovery!.Complete
            },
        };
        foreach (IAsyncDisposable handle in new IAsyncDisposable[] { snapshot, liveOnly, backfill, reports })
        {
            await handle.DisposeAsync();
        }

        await ReleasedAsync(id, "reconnect");
        await ControlAsync(id + "/close");
        return result;
    }

    private async Task<JsonObject> UnusableCheckpointAsync()
    {
        var (id, url) = await OpenAsync("real", history: true);
        await using var client = Client(url);
        var before = (await client.GetHistoryAvailabilityAsync(cancellationToken: Ct)).CommittedPosition;
        await EmitAsync(id, "unit-a", 1);
        await ControlAsync(id + "/retain");
        await client.ConnectAsync(Ct);
        var expired = await client.SubscribeSignalsAsync([Level], Recovering(RecoveryMode.HistoricalBackfill, before), Ct);
        var foreign = await client.SubscribeSignalsAsync([Level],
            Recovering(RecoveryMode.HistoricalBackfill, before with { Lineage = "m4-other-lineage" }), Ct);
        Delivered[] all = [Delivered.From(expired), Delivered.From(foreign)];
        await EmitAsync(id, "unit-a", 2);
        await UntilAsync(() => all.All(d => d.Saw(2)), "delivery before the outage");
        await ControlAsync(id + "/disconnect");
        await EmitAsync(id, "unit-a", 3);
        await ControlAsync(id + "/reconnect");
        await UntilAsync(() => new[] { expired, foreign }.All(h => h.LastRecovery is not null && Snapshot(h) == 3), "restoration");

        var result = new JsonObject();
        foreach (var (name, handle, delivered) in new[] { ("expired", expired, all[0]), ("foreign", foreign, all[1]) })
        {
            result[name] = new JsonObject
            {
                ["delivered"] = delivered.Levels,
                ["snapshot"] = Snapshot(handle),
                ["complete"] = handle.LastRecovery!.Complete,
                // SDK-specific wording: the runner asserts it per SDK instead of comparing it.
                ["diagnostic"] = handle.LastRecovery.Reason,
            };
            await handle.DisposeAsync();
        }

        await ReleasedAsync(id, "unusableCheckpoint");
        await ControlAsync(id + "/close");
        return result;
    }

    // ---- Restart, lineage reset and expiry over REST --------------------------------------------------------------------

    private static async Task<string> CodeAsync(Func<Task> call) => (await Assert.ThrowsAsync<MoavApiException>(call)).Code ?? "";

    private static string Now() => DateTimeOffset.UtcNow.UtcDateTime.ToString("O", CultureInfo.InvariantCulture);

    private static JsonArray Occurrences(RecoveryResult page) => [.. page.Items.Select(i =>
        (JsonNode)$"{i.Report.Data.GetProperty("sampleLevel").GetInt32()}:{i.Report.CatalogRevision}:{i.Signals.Count}")];

    private static async Task<int?> CurrentAsync(CommunicationClient client) =>
        (await client.QueryCurrentSignalsAsync([Level], Ct)).Items.Single().Latest?.Value?.GetInt32();

    private async Task<JsonObject> RestartAsync()
    {
        var (id, url) = await OpenAsync("real", history: true);
        var result = new JsonObject();
        HistoryPosition checkpoint;
        string start;
        await using (var client = Client(url))
        {
            var before = (await client.GetHistoryAvailabilityAsync(cancellationToken: Ct)).CommittedPosition;
            await Task.Delay(20, Ct);
            start = Now();
            await EmitAsync(id, "unit-a", 1);
            var processed = await client.QueryRecoveryAsync(new(before), Ct);
            result["processed"] = Occurrences(processed);
            checkpoint = processed.Items[^1].Position;
            await EmitAsync(id, "unit-a", 2, 3);
        }

        url = new((await ControlAsync(id + "/restart", new { revision = "demo-a-r2" }))["url"]!.ToString());
        await using (var client = Client(url))
        {
            await EmitAsync(id, "unit-a", 4);
            var first = await client.QueryRecoveryAsync(new(checkpoint, Limit: 1), Ct);
            await EmitAsync(id, "unit-a", 5);
            var rest = await client.QueryRecoveryAsync(new(first.Items[0].Position, first.Through), Ct);
            var parent = await client.GetHistoryParentAsync(first.Items[0].Report.ObservationRef, Ct);
            result["first"] = Occurrences(first);
            result["rest"] = Occurrences(rest);
            result["more"] = new JsonArray(first.HasMore, rest.HasMore);
            result["parent"] = $"{parent.Item.Report.CatalogRevision}:{parent.Schema.SchemaId}:{parent.Schema.Version}";
            result["coverageAcrossRestart"] = Wire((await client.GetHistoryAvailabilityAsync(start, Now(), Ct)).ReceiptCoverage.Status);
        }

        url = new((await ControlAsync(id + "/restart", new { freshDatabase = true }))["url"]!.ToString());
        await using (var client = Client(url))
        {
            result["newLineage"] = await CodeAsync(() => client.QueryRecoveryAsync(new(checkpoint), Ct));
            result["newLineageCurrent"] = await CurrentAsync(client);
            await EmitAsync(id, "unit-a", 6);
            await client.ConnectAsync(Ct);
            var handle = await client.SubscribeSignalsAsync(Request(Level), Ct);
            result["newLineageSnapshot"] = Snapshot(handle);
            await handle.DisposeAsync();
            await ReleasedAsync(id, "newLineage");

            var before = (await client.GetHistoryAvailabilityAsync(cancellationToken: Ct)).CommittedPosition;
            await Task.Delay(20, Ct);
            var from = Now();
            await EmitAsync(id, "unit-a", 7);
            await ControlAsync(id + "/retain");
            result["expired"] = await CodeAsync(() => client.QueryRecoveryAsync(new(before), Ct));
            result["expiredCurrent"] = await CurrentAsync(client);
            result["expiredCoverage"] = Wire((await client.GetHistoryAvailabilityAsync(from, Now(), Ct)).ReceiptCoverage.Status);
        }

        await ControlAsync(id + "/close");
        return result;
    }
}
