using System.Globalization;
using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Time.Testing;
using Moav.Contracts.History;
using Moav.Contracts.Identity;
using Moav.Contracts.Observations;
using Moav.Contracts.Serialization;
using Moav.Contracts.Subscriptions;

namespace Moav.Client.Tests;

/// <summary>Every <c>sdk-parity</c> fixture, executed through the SDK against the real gateway.</summary>
public sealed class SdkParityTests
{
    private const string Provider = "demo.parity";
    private static readonly SchemaReference Schema = new("parity.packet", 1);
    private static readonly ReportKey Rig1 = new(Provider, "rig-1", "parity.packet");

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private sealed record Packet(string Counter, string Total, string Amount, double? Ratio, string? Note, string Moment);

    [Fact]
    public async Task Wire_responses_typed_reads_and_rejected_reports_match_the_fixture()
    {
        var cases = Parity.Load("cases.json");
        var wire = Parity.Load("wire.json");
        var clock = new FakeTimeProvider(DateTimeOffset.Parse(cases["admittedAt"]!.ToString(), CultureInfo.InvariantCulture));
        await using var gateway = new ParityGateway(clock: clock);
        await gateway.InitializeAsync();
        foreach (var item in cases["reports"]!.AsArray())
        {
            gateway.Source.Emit(item!["report"]!);
        }

        await using var client = gateway.CreateSdkClient();
        var signalKeys = wire["signals"]!["request"]!["streams"].Deserialize<StreamKey[]>(MoavJson.Options)!
            .ToArray();
        var reportKeys = wire["reports"]!["request"]!["streams"].Deserialize<ReportKey[]>(MoavJson.Options)!;

        // Ingestion is asynchronous: wait for the last accepted report, then for the rejected ones behind it to drain.
        await Eventually.TrueAsync(
            async () => (await client.QueryCurrentReportsAsync(reportKeys, Ct)).Items[0].Latest?.ObservationId == "p-2",
            "the accepted reports");

        var signals = await client.QueryCurrentSignalsAsync(signalKeys, Ct);
        var reports = await client.QueryCurrentReportsAsync(reportKeys, Ct);
        AssertWire(wire["signals"]!["response"]!, signals, signals.GatewaySessionId, cases);
        AssertWire(wire["reports"]!["response"]!, reports, reports.GatewaySessionId, cases);

        foreach (var read in cases["typedReads"]!.AsArray())
        {
            var key = new StreamKey(Provider, read!["entityId"]!.ToString(), read["signalId"]!.ToString());
            var version = read["schemaVersion"]!.GetValue<int>();
            var schema = Schema with { Version = version };
            switch (read["requestedType"]!.ToString())
            {
                case "int32": await Read(client, read, key, SignalTypes.Int32, schema, v => v.ToString(CultureInfo.InvariantCulture)); break;
                case "int64": await Read(client, read, key, SignalTypes.Int64, schema, v => v.ToString(CultureInfo.InvariantCulture)); break;
                case "uint64": await Read(client, read, key, SignalTypes.UInt64, schema, v => v.ToString(CultureInfo.InvariantCulture)); break;
                case "decimal": await Read(client, read, key, SignalTypes.Decimal, schema, v => v.Text); break;
                case "timestamp": await Read(client, read, key, SignalTypes.Timestamp, schema, v => v.Text); break;
                case "float64": await Read(client, read, key, SignalTypes.Float64, schema, v => v.ToString(CultureInfo.InvariantCulture)); break;
                case "string": await Read(client, read, key, SignalTypes.String, schema, v => v); break;
                default: Assert.Fail("Unknown requested type."); break;
            }
        }

        var typed = await client.ReadReportAsync(Rig1, new ReportContract<Packet>(Schema), Ct);
        Assert.Equal(TypedReadOutcome.Value, typed.Outcome);
        Assert.Equal("18446744073709551615", typed.Report!.Value.Total);
        Assert.Equal("2026-01-01T10:00:00.9999999Z", typed.Report.Value.Moment);
        Assert.Equal(TypedReadOutcome.Unavailable, (await client.ReadReportAsync(Rig1 with { EntityId = "rig-2" }, new ReportContract<Packet>(Schema), Ct)).Outcome);
        Assert.Equal(TypedReadOutcome.SchemaMismatch, (await client.ReadReportAsync(Rig1, new ReportContract<Packet>(Schema with { Version = 2 }), Ct)).Outcome);
        Assert.Equal(TypedReadOutcome.SchemaMismatch, (await client.ReadReportAsync(Rig1, new ReportContract<Packet>(Schema with { SchemaId = "other" }), Ct)).Outcome);

        // Every report the gateway rejects is also rejected by strict validation in the SDK.
        var accepted = reports.Items[0].Latest!;
        foreach (var item in cases["reports"]!.AsArray())
        {
            var report = item!["report"]!;
            var observation = accepted with
            {
                SchemaVersion = report["schemaVersion"]!.GetValue<int>(),
                Data = JsonSerializer.SerializeToElement(report["data"]),
            };
            var error = await Record.ExceptionAsync(() => client.ValidateReportAsync(observation, Ct));
            switch (item["rejection"]?.ToString())
            {
                case null: Assert.Null(error); break;
                case "SCHEMA_VERSION_MISMATCH": Assert.IsType<MoavCompatibilityException>(error); break;
                default: Assert.IsType<MoavValidationException>(error); break;
            }
        }
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    public async Task Cache_provenance_matches_the_fixture(int index)
    {
        var expected = Parity.Load("cases.json")["cacheProvenance"]![index]!;
        await using var gateway = new ParityGateway();
        await gateway.InitializeAsync();
        await using var client = gateway.CreateSdkClient();
        await client.ConnectAsync(Ct);
        var key = new StreamKey(Provider, "rig-1", "parity.counter");
        var cache = client.CreateSignalCache(4);
        var lease = await cache.SubscribeAsync([key], cancellationToken: Ct);
        gateway.Source.Emit(Parity.Accepted(Parity.Load("cases.json"))[0]);
        await Eventually.TrueAsync(() => cache.TryGet(key, out _), "cached observation");
        cache.TryGet(key, out var held);

        var restored = expected["restored"]!.GetValue<bool>();
        var recovered = expected["recovered"]!.GetValue<bool>();
        if (restored || recovered)
        {
            var next = held!.Latest with
            {
                IngestionSequence = held.Latest.IngestionSequence + 1,
                RestoredFrom = restored ? new RestoredFrom("older", 1) : null,
            };
            ((CommunicationClient.SignalCache)cache).Apply(lease, new SignalBatch(next.GatewaySessionId, 1, "s", 1, recovered ? 0 : 1, [next]));
        }

        if (!expected["connected"]!.GetValue<bool>())
        {
            await client.DisconnectAsync(Ct);
        }

        Assert.True(cache.TryGet(key, out var cached));
        Assert.Equal(expected["origin"]!.ToString(), cached!.Origin.ToString(), ignoreCase: true);
        Assert.Equal(expected["stale"]!.GetValue<bool>(), cached.Stale);
    }

    [Fact]
    public async Task Bounded_recovery_reaches_the_expected_snapshot_and_keeps_it_on_the_handle()
    {
        var cases = Parity.Load("cases.json");
        var recovery = cases["recovery"]!;
        await using var gateway = new ParityGateway(history: true);
        await gateway.InitializeAsync();
        var missed = recovery["missed"]!.AsArray();
        var baseline = Parity.Accepted(cases);
        using var handler = new PagedRecovery(recovery["pageLimit"]!.GetValue<int>());
        using var http = new HttpClient(handler);
        await using var client = gateway.CreateSdkClient(http);
        foreach (var report in baseline)
        {
            gateway.Source.Emit(report);
        }

        await RecordedAsync(client, baseline.Length);
        await client.ConnectAsync(Ct);
        var keys = recovery["expectedSnapshot"]!.AsArray()
            .Select(item => new StreamKey(Provider, item!["entityId"]!.ToString(), item["signalId"]!.ToString())).ToArray();
        await using var handle = await client.SubscribeSignalsAsync(keys, new SignalSubscriptionOptions
        {
            Delivery = DeliveryMode.EveryObservation,
            QualityPolicy = QualityPolicy.ExcludeDuplicates,
            Recovery = new(RecoveryMode.HistoricalBackfill, TimeSpan.FromMinutes(1)),
        }, Ct);
        var first = handle.Snapshot!;

        var verifying = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        client.VerificationReadHookForTests = () =>
        {
            verifying.TrySetResult();
            return release.Task;
        };
        gateway.AbortHubConnections();
        await verifying.Task.WaitAsync(KestrelGateway.HangGuard, Ct);
        foreach (var report in missed)
        {
            gateway.Source.Emit(report!);
        }

        await RecordedAsync(client, baseline.Length + missed.Count);
        handler.AfterFirstPage = async () =>
        {
            gateway.Source.Emit(recovery["beyondBound"]!);
            await RecordedAsync(client, baseline.Length + missed.Count + 1);
        };
        release.SetResult();
        await Eventually.TrueAsync(() => handle.LastRecovery != null, "recovery");

        Assert.True(handle.LastRecovery!.Complete, handle.LastRecovery.Reason);
        Assert.True(handle.Snapshot!.Generation > first.Generation);
        foreach (var item in recovery["expectedSnapshot"]!.AsArray())
        {
            var state = Assert.Single(handle.Snapshot.States, s => s.SignalId == item!["signalId"]!.ToString());
            Assert.Equal(item!["availability"]!.ToString(), state.Latest!.Availability.ToString(), ignoreCase: true);
            Assert.Equal(item.AsObject().ContainsKey("value"), state.Latest.Value is not null);
            Assert.Equal(item["value"]?.ToJsonString() ?? "null", state.Latest.Value?.GetRawText() ?? "null");
            Assert.Equal(item["lastValid"]!.ToJsonString(), state.LastValid!.Value!.Value.GetRawText());
            Assert.Equal(item["sourceTimestamp"]!.ToString(), UtcTimestamp.ToWire(state.Latest.SourceTimestamp!.Value));
        }

        // Recovered occurrences come first (batch sequence zero), then what arrived beyond the scan bound.
        var seen = new List<SignalObservation>();
        var recovered = new HashSet<string>(StringComparer.Ordinal);
        await foreach (var batch in handle.ReadAllAsync(Ct))
        {
            seen.AddRange(batch.Observations);
            if (batch.BatchSequence == 0)
            {
                recovered.UnionWith(batch.Observations.Select(o => o.ObservationRef));
            }

            if (batch.Observations.Any(o => o.SignalId == "parity.counter" && o.Value!.Value.GetString() == "5"))
            {
                break;
            }
        }

        var counters = seen.Where(o => o.SignalId == "parity.counter").Select(o => o.Value!.Value.GetString()).ToArray();
        Assert.Equal(["3", "4", "5"], counters);
        // The first bounded scan stops before 'beyondBound'. The SDK then rechecks persistence lag (api.md §Recovery) with
        // a second bound, which may return it from history; either way it is delivered once.
        var firstBound = handler.Scanned.Where(page => page.Through == handler.Scanned[0].Through).SelectMany(page => page.Counters);
        Assert.Equal(["3", "4", "3"], firstBound);
        Assert.Equal(3, recovered.Count);
    }

    private static async Task Read<T>(CommunicationClient client, JsonNode read, StreamKey key, SignalType<T> type, SchemaReference schema, Func<T, string> text)
    {
        var reading = await client.ReadSignalAsync(key, new SignalContract<T>(type, schema), Ct);
        Assert.Equal(read["outcome"]!.ToString(), reading.Outcome.ToString(), ignoreCase: true);
        if (reading.Outcome == TypedReadOutcome.Value)
        {
            Assert.Equal(read["value"]!.ToString(), text(reading.Value));
        }
        else
        {
            Assert.Throws<InvalidOperationException>(() => reading.Value);
        }

        if (read["lastValid"] is { } lastValid)
        {
            Assert.Equal(lastValid.ToString(), text(reading.LastValid!.Value));
        }
    }

    private static void AssertWire<T>(JsonNode expected, T actual, string session, JsonNode cases)
    {
        var text = JsonSerializer.Serialize(actual, MoavJson.Options)
            .Replace(session, cases["gatewaySessionId"]!.ToString(), StringComparison.Ordinal);
        Assert.True(JsonNode.DeepEquals(expected, JsonNode.Parse(text)), text);
    }

    private static Task RecordedAsync(CommunicationClient client, int occurrences) =>
        Eventually.TrueAsync(
            async () =>
            {
                var history = await client.QueryReportHistoryAsync(
                    new HistoryQuery<ReportKey>([Rig1], "2026-01-01T00:00:00Z", "2100-01-01T00:00:00Z"), Ct);
                return history.Items[0].Items.Count == occurrences;
            },
            $"{occurrences} recorded occurrences");

    /// <summary>Pages the SDK's recovery scan with the fixture's page limit and runs a hook after the first page.</summary>
    private sealed class PagedRecovery(int limit) : DelegatingHandler(new SocketsHttpHandler())
    {
        public Func<Task>? AfterFirstPage { get; set; }

        /// <summary>The bound and counter values of every recovery page, in request order.</summary>
        public List<(string Through, string[] Counters)> Scanned { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var recovery = request.RequestUri!.AbsolutePath.EndsWith("/history/recovery/query", StringComparison.Ordinal);
            if (recovery)
            {
                var body = JsonNode.Parse(await request.Content!.ReadAsStringAsync(cancellationToken))!;
                body["limit"] = limit;
                request.Content = new StringContent(body.ToJsonString(), System.Text.Encoding.UTF8, "application/json");
            }

            var response = await base.SendAsync(request, cancellationToken);
            if (recovery)
            {
                await response.Content.LoadIntoBufferAsync(cancellationToken);
                var page = JsonNode.Parse(await response.Content.ReadAsStringAsync(cancellationToken))!;
                Scanned.Add((page["through"]!.ToJsonString(),
                    [.. page["items"]!.AsArray().Select(item => item!["report"]!["data"]!["counter"]!.ToString())]));
            }

            if (recovery && AfterFirstPage is { } hook)
            {
                Assert.Equal(HttpStatusCode.OK, response.StatusCode);
                AfterFirstPage = null;
                await hook();
            }

            return response;
        }
    }
}
