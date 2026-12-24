using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;
using Moav.Contracts.History;
using Moav.Contracts.Identity;
using Moav.Contracts.Quality;
using Moav.Contracts.Subscriptions;

namespace Moav.Client.Tests;

/// <summary>Typed subscriptions, catalog resolution, the signal cache and recovery, against the real gateway.</summary>
public sealed class SdkFeatureTests : IAsyncLifetime
{
    private const string Provider = "demo.parity";
    private const string Maximum = "9223372036854775807";
    private const string Minimum = "-9223372036854775808";
    private static readonly SchemaReference Schema = new("parity.packet", 1);
    private static readonly ReportKey Rig1 = new(Provider, "rig-1", "parity.packet");
    private static readonly StreamKey Counter = new(Provider, "rig-1", "parity.counter");
    private static readonly StreamKey Note = new(Provider, "rig-1", "parity.note");

    private readonly ParityGateway gateway = new();
    private readonly Intercept intercept = new();
    private HttpClient http = null!;
    private CommunicationClient client = null!;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static JsonNode ValidationCases => JsonNode.Parse(
        File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Fixtures", "validation-parity.json")))!;

    [Fact]
    public async Task Typed_reads_reject_invalid_measurements()
    {
        await EmitAsync(0);
        foreach (var row in ValidationCases["validity"]!.AsArray())
        {
            intercept.Rewrite = (path, body) =>
            {
                if (path.EndsWith("/current/signals/query", StringComparison.Ordinal))
                {
                    var item = body["items"]![0]!;
                    var field = row![0]!.ToString();
                    item[field] ??= item["latest"]!.DeepClone();
                    item[field]!["validity"] = row[1]!.ToString();
                }
            };
            await Assert.ThrowsAsync<MoavValidationException>(() =>
                client.ReadSignalAsync(Counter, new SignalContract<long>(SignalTypes.Int64, Schema), Ct));
        }
    }

    private static JsonNode[] Reports => Parity.Accepted(Parity.Load("cases.json"));

    private sealed record Packet(string Counter, string? Note);

    public async ValueTask InitializeAsync()
    {
        await gateway.InitializeAsync();
        http = new HttpClient(intercept);
        client = gateway.CreateSdkClient(http);
    }

    public async ValueTask DisposeAsync()
    {
        await client.DisposeAsync();
        http.Dispose();
        await gateway.DisposeAsync();
    }

    [Theory]
    [InlineData("signals", "latest")]
    [InlineData("signals", "lastValid")]
    [InlineData("reports", "latest")]
    public async Task Typed_reads_reject_unverified_revisions(string kind, string field)
    {
        await EmitAsync(0);
        intercept.Rewrite = (path, body) =>
        {
            if (path.EndsWith($"/current/{kind}/query", StringComparison.Ordinal))
            {
                var item = body["items"]![0]!;
                item[field] ??= item["latest"]!.DeepClone();
                item[field]!["catalogRevision"] = "previous";
            }
        };

        var outcome = kind == "signals"
            ? (await client.ReadSignalAsync(Counter, new SignalContract<long>(SignalTypes.Int64, Schema), Ct)).Outcome
            : (await client.ReadReportAsync(Rig1, new ReportContract<Packet>(Schema), Ct)).Outcome;
        Assert.Equal(TypedReadOutcome.SchemaMismatch, outcome);
    }

    [Fact]
    public async Task Typed_subscriptions_deliver_the_snapshot_and_live_values()
    {
        await EmitAsync(0);
        await client.ConnectAsync(Ct);
        await using var signal = await client.SubscribeSignalAsync(Counter, new SignalContract<long>(SignalTypes.Int64, Schema), cancellationToken: Ct);
        await using var report = await client.SubscribeReportAsync(Rig1, new ReportContract<Packet>(Schema), cancellationToken: Ct);

        Assert.Equal(long.MinValue, Assert.Single(await signal.ReadSnapshotAsync(Ct)).Value);
        Assert.Equal("first note", Assert.Single(await report.ReadSnapshotAsync(Ct)).Value.Note);

        await EmitAsync(1);
        await using var values = signal.ReadAllAsync(Ct).GetAsyncEnumerator(Ct);
        Assert.True(await values.MoveNextAsync());
        Assert.Equal(long.MaxValue, Assert.Single(values.Current).Value);
        await using var packets = report.ReadAllAsync(Ct).GetAsyncEnumerator(Ct);
        Assert.True(await packets.MoveNextAsync());
        Assert.Equal(Maximum, Assert.Single(packets.Current).Value.Counter);
    }

    [Fact]
    public async Task A_report_that_violates_its_schema_never_reaches_a_typed_consumer()
    {
        // The second report has no 'note': requiring it makes only that report invalid.
        intercept.Rewrite = (path, body) =>
        {
            if (path.Contains("/schemas/", StringComparison.Ordinal))
            {
                body["schema"]!["required"]!.AsArray().Add("note");
            }
        };
        await EmitAsync(0);
        await client.ConnectAsync(Ct);
        await using var subscription = await client.SubscribeReportAsync(Rig1, new ReportContract<Packet>(Schema), cancellationToken: Ct);
        Assert.Single(await subscription.ReadSnapshotAsync(Ct));

        await EmitAsync(1);
        var delivered = new List<TypedReport<Packet>>();
        await Assert.ThrowsAsync<MoavValidationException>(async () =>
        {
            await foreach (var batch in subscription.ReadAllAsync(Ct))
            {
                delivered.AddRange(batch);
            }
        });

        Assert.Empty(delivered);
        await Eventually.TrueAsync(() => gateway.Subscriptions == 0, "the rejected subscription to be released");
        await Assert.ThrowsAsync<MoavValidationException>(() => client.ReadReportAsync(Rig1, new ReportContract<Packet>(Schema), Ct));
    }

    [Fact]
    public async Task A_contract_that_does_not_fit_leaves_no_subscription()
    {
        await client.ConnectAsync(Ct);

        await Assert.ThrowsAsync<MoavCompatibilityException>(
            () => client.SubscribeSignalAsync(Counter, new SignalContract<int>(SignalTypes.Int32, Schema), cancellationToken: Ct));
        await Assert.ThrowsAsync<MoavCompatibilityException>(
            () => client.SubscribeReportAsync(Rig1, new ReportContract<Packet>(Schema with { Version = 2 }), cancellationToken: Ct));
        await Assert.ThrowsAsync<MoavCompatibilityException>(
            () => client.ReadSignalAsync(Counter with { Id = "missing" }, new SignalContract<long>(SignalTypes.Int64, Schema), Ct));

        Assert.Equal(0, gateway.Subscriptions);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    public async Task A_typed_subscription_verifies_again_when_the_catalog_revision_differs(int nextVersion)
    {
        // The contract is first verified against an older catalog; the observations carry the running one.
        var version = 1;
        intercept.Rewrite = (path, body) =>
        {
            if (path.EndsWith("/catalog", StringComparison.Ordinal))
            {
                body["revision"] = "older";
                body["reports"]![0]!["schemaVersion"] = version;
            }
        };
        await EmitAsync(0);
        await client.ConnectAsync(Ct);
        await using var subscription = await client.SubscribeSignalAsync(Counter, new SignalContract<long>(SignalTypes.Int64, Schema), cancellationToken: Ct);
        version = nextVersion;

        await Assert.ThrowsAsync<MoavCompatibilityException>(() => subscription.ReadSnapshotAsync(Ct));
        await Eventually.TrueAsync(() => gateway.Subscriptions == 0, "the incompatible subscription to be released");
    }

    [Fact]
    public async Task A_changed_catalog_revision_is_refreshed_and_removed_streams_fail_alone()
    {
        var changed = false;
        intercept.Rewrite = (path, body) =>
        {
            if (!changed)
            {
                return;
            }

            if (path.EndsWith("/system/info", StringComparison.Ordinal))
            {
                body["catalogRevision"] = "changed";
            }
            else if (path.EndsWith("/catalog", StringComparison.Ordinal))
            {
                body["revision"] = "changed";
                var signals = body["signals"]!.AsArray();
                signals.Remove(signals.Single(s => s!["id"]!.ToString() == Note.Id));
            }
        };
        await EmitAsync(0);
        await client.ConnectAsync(Ct);
        var removed = await client.SubscribeSignalsAsync([Note], null, Ct);
        await using var kept = await client.SubscribeSignalsAsync([Counter], null, Ct);
        var first = kept.Snapshot!;

        changed = true;
        gateway.AbortHubConnections();

        var failure = await Assert.ThrowsAsync<MoavSubscriptionException>(() => removed.Completion.WaitAsync(KestrelGateway.HangGuard, Ct));
        Assert.Equal("STREAM_REMOVED", failure.Code);
        await Eventually.TrueAsync(() => kept.Status == SubscriptionStatus.Live && kept.Snapshot!.Generation > first.Generation, "the kept handle");
        Assert.Equal("changed", (await client.GetCatalogAsync(cancellationToken: Ct)).Revision);
    }

    [Fact]
    public async Task Live_only_recovery_skips_values_from_before_the_reconnect()
    {
        await EmitAsync(0);
        await client.ConnectAsync(Ct);
        await using var handle = await client.SubscribeSignalsAsync(
            [Counter],
            new SignalSubscriptionOptions { IncludeSnapshot = false, Recovery = new(RecoveryMode.LiveOnly) },
            Ct);
        // Hold the reconnect in verification so that a report is certainly admitted while the handle is not restored.
        var verifying = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var restored = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        client.VerificationReadHookForTests = () =>
        {
            verifying.TrySetResult();
            return release.Task;
        };
        handle.StatusChanged += (_, _) =>
        {
            if (handle.Status == SubscriptionStatus.Live)
            {
                restored.TrySetResult();
            }
        };
        gateway.AbortHubConnections();
        await verifying.Task.WaitAsync(KestrelGateway.HangGuard, Ct);
        await EmitAsync(1);
        release.SetResult();
        await restored.Task.WaitAsync(KestrelGateway.HangGuard, Ct);
        var after = Parity.Load("cases.json")["recovery"]!["missed"]![0]!;
        gateway.Source.Emit(after);

        await using var batches = handle.ReadAllAsync(Ct).GetAsyncEnumerator(Ct);
        Assert.True(await batches.MoveNextAsync());
        Assert.Equal("3", Assert.Single(batches.Current.Observations).Value!.Value.GetString());
        Assert.Null(handle.Snapshot);
    }

    [Fact]
    public async Task Catalog_searches_resolve_to_explicit_streams()
    {
        var search = new CatalogSearch { ProviderId = Provider, CategoryPath = ["Parity"], Text = "counter" };
        Assert.Equal("parity.counter", Assert.Single(await client.FindSignalsAsync(search, Ct)).Id);
        Assert.Equal([Counter, Counter with { EntityId = "rig-2" }], await client.ResolveSignalStreamsAsync(search, Ct));
        Assert.Equal([Counter], await client.ResolveSignalStreamsAsync(search with { EntityId = "rig-1" }, Ct));
        Assert.Equal([Rig1], await client.ResolveReportStreamsAsync(new CatalogSearch { Tags = ["sample"], EntityId = "rig-1" }, Ct));
        Assert.Equal(
            ["parity.total"],
            (await client.FindSignalsAsync(new CatalogSearch { ValueType = Contracts.Catalog.LogicalValueType.UInt64 }, Ct)).Select(s => s.Id));
        Assert.Empty(await client.FindReportsAsync(new CatalogSearch { CategoryPath = ["Other"] }, Ct));
        Assert.Empty(await client.FindSignalsAsync(new CatalogSearch { EntityId = "missing" }, Ct));
    }

    [Fact]
    public async Task The_DI_overload_uses_the_applications_transport_and_leaves_it_open()
    {
        var services = new ServiceCollection();
        services.AddMoavClient(options => options.BaseAddress = gateway.BaseAddress, _ => http);
        await using (var provider = services.BuildServiceProvider())
        {
            var injected = provider.GetRequiredService<ICommunicationClient>();
            var reading = await injected.ReadSignalAsync(Counter, new SignalContract<long>(SignalTypes.Int64, Schema), Ct);
            Assert.Equal(TypedReadOutcome.Unavailable, reading.Outcome);
            Assert.Equal(ConnectionStatus.Disconnected, injected.Status);
        }

        using var response = await http.GetAsync(new Uri(gateway.BaseAddress, "health/ready"), Ct);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    }

    [Fact]
    public async Task Cache_entries_are_bounded_evicted_by_use_and_isolated()
    {
        await EmitAsync(0);
        await client.ConnectAsync(Ct);
        var template = (await client.QueryCurrentSignalsAsync([Counter], Ct)).Items[0].Latest!;
        await using var other = gateway.CreateSdkClient();
        await using var cache = client.CreateSignalCache(2);
        await using var separate = client.CreateSignalCache(2);
        await using var foreign = other.CreateSignalCache(2);
        // rig-2 never reports, so only the applied batches put entries into the cache.
        var lease = await cache.SubscribeAsync([Counter with { EntityId = "rig-2" }], cancellationToken: Ct);
        var (a, b, c) = (Counter, Counter with { ProviderId = "demo.other" }, Note);

        Apply(a, 1);
        Apply(b, 2);
        Assert.True(cache.TryGet(a, out var first));
        Assert.True(cache.TryGet(b, out var second));
        Assert.Equal(Provider, first!.Latest.ProviderId);
        Assert.Equal("demo.other", second!.Latest.ProviderId);
        Assert.True(cache.TryGet(a, out _));
        Apply(c, 3);

        Assert.Equal(2, cache.Count);
        Assert.False(cache.TryGet(b, out _));
        Assert.True(cache.TryGet(a, out _));
        Assert.True(cache.TryGet(c, out _));
        Assert.False(separate.TryGet(a, out _));
        Assert.False(foreign.TryGet(a, out _));

        foreach (var flag in ValidationCases["flags"]!.AsArray())
        {
            Apply(a, 4, Enum.Parse<ObservationFlags>(flag!.ToString(), ignoreCase: true));
            Assert.True(cache.TryGet(a, out var retained));
            Assert.Equal(first.Latest.IngestionSequence, retained!.Latest.IngestionSequence);
        }

        void Apply(StreamKey key, long step, ObservationFlags flags = default)
        {
            var next = template with
            {
                ProviderId = key.ProviderId,
                EntityId = key.EntityId,
                SignalId = key.Id,
                Flags = flags,
                IngestionSequence = template.IngestionSequence + step,
            };
            ((CommunicationClient.SignalCache)cache).Apply(lease, new SignalBatch(next.GatewaySessionId, 1, "s", 1, step, [next]));
        }
    }

    [Fact]
    public async Task Cache_refreshes_after_recovery_and_releases_inactive_interests()
    {
        await client.ConnectAsync(Ct);
        await using var cache = client.CreateSignalCache(4);
        var first = await cache.SubscribeAsync([Counter], cancellationToken: Ct);
        var second = await cache.SubscribeAsync([Counter], cancellationToken: Ct);
        await EmitAsync(0);
        await Eventually.TrueAsync(() => Cached(cache) == Minimum, "the first value");

        gateway.AbortHubConnections();
        await EmitAsync(1);
        await Eventually.TrueAsync(() => Cached(cache) == Maximum && cache.TryGet(Counter, out var held) && !held!.Stale, "the refreshed value");

        await first.DisposeAsync();
        await first.DisposeAsync();
        Assert.Equal(1, cache.Count);
        await second.DisposeAsync();
        Assert.Equal(0, cache.Count);
        await Eventually.TrueAsync(() => gateway.Subscriptions == 0, "the leases to be released");
    }

    [Fact]
    public async Task A_stale_cache_never_replaces_a_REST_read_and_ends_with_its_client()
    {
        await client.ConnectAsync(Ct);
        var cache = client.CreateSignalCache(4);
        await cache.SubscribeAsync([Counter], cancellationToken: Ct);
        await EmitAsync(0);
        await Eventually.TrueAsync(() => Cached(cache) == Minimum, "the first value");
        await client.DisconnectAsync(Ct);
        await EmitAsync(1);

        var current = (await client.QueryCurrentSignalsAsync([Counter], Ct)).Items[0].Latest!;
        Assert.Equal(Maximum, current.Value!.Value.GetString());
        Assert.True(cache.TryGet(Counter, out var held));
        Assert.Equal(Minimum, held!.Latest.Value!.Value.GetString());
        Assert.True(held.Stale);

        await Assert.ThrowsAsync<ArgumentException>(() => cache.SubscribeAsync([Counter], new(RecoveryMode.LiveOnly), Ct));
        Assert.Throws<ArgumentOutOfRangeException>(() => client.CreateSignalCache(0));
        await client.DisposeAsync();
        Assert.Throws<ObjectDisposedException>(() => cache.TryGet(Counter, out _));
        Assert.Throws<ObjectDisposedException>(() => client.CreateSignalCache(1));
    }

    [Fact]
    public async Task Cancelling_one_connect_waiter_leaves_the_shared_attempt_running()
    {
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var infoReads = 0;
        intercept.Before = (path, token) =>
        {
            if (!path.EndsWith("/system/info", StringComparison.Ordinal))
            {
                return Task.CompletedTask;
            }

            Interlocked.Increment(ref infoReads);
            return release.Task.WaitAsync(token);
        };
        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        var cancelled = client.ConnectAsync(cancel.Token);
        var waiting = client.ConnectAsync(Ct);
        await Eventually.TrueAsync(() => Volatile.Read(ref infoReads) == 1, "the shared attempt");

        await cancel.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => cancelled);
        release.SetResult();
        await waiting.WaitAsync(KestrelGateway.HangGuard, Ct);

        Assert.Equal(ConnectionStatus.Connected, client.Status);
        Assert.Equal(1, infoReads);
    }

    [Fact]
    public async Task At_most_four_historical_reads_run_at_once()
    {
        await using var recording = new ParityGateway(history: true);
        await recording.InitializeAsync();
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var started = 0;
        intercept.Before = (_, token) =>
        {
            Interlocked.Increment(ref started);
            return release.Task.WaitAsync(token);
        };
        await using var reader = recording.CreateSdkClient(http);

        var reads = Enumerable.Range(0, 6)
            .Select(_ => reader.GetHistoryAvailabilityAsync("2026-01-01T00:00:00Z", "2026-01-02T00:00:00Z", Ct))
            .ToArray();
        await Eventually.TrueAsync(() => Volatile.Read(ref started) == 4, "four reads in flight");
        Assert.Equal(4, Volatile.Read(ref started));
        release.SetResult();
        await Task.WhenAll(reads).WaitAsync(KestrelGateway.HangGuard, Ct);

        Assert.Equal(6, started);
    }

    [Fact]
    public async Task Disposal_stops_a_pending_retry_and_rejects_reuse()
    {
        var clock = new FakeTimeProvider();
        using var handler = new FakeHandler((_, _) => FakeHandler.Problem(HttpStatusCode.ServiceUnavailable, "PROVIDER_UNAVAILABLE"));
        using var transport = new HttpClient(handler);
        var disposed = new CommunicationClient(
            new CommunicationClientOptions { BaseAddress = new Uri("http://gateway.test/"), TimeProvider = clock }, transport);
        var pending = disposed.GetSystemInfoAsync(Ct);
        await Eventually.TrueAsync(() => handler.Count == 1, "the first attempt");

        await disposed.DisposeAsync();
        await disposed.DisposeAsync();
        await Assert.ThrowsAnyAsync<Exception>(() => pending.WaitAsync(KestrelGateway.HangGuard, Ct));
        clock.Advance(TimeSpan.FromMinutes(1));

        Assert.Equal(1, handler.Count);
        await Assert.ThrowsAsync<ObjectDisposedException>(() => disposed.GetSystemInfoAsync(Ct));
        using var response = await transport.GetAsync(new Uri("http://gateway.test/"), Ct);
        Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
    }

    private static string? Cached(ISignalCache cache) =>
        cache.TryGet(Counter, out var held) ? held!.Latest.Value!.Value.GetString() : null;

    /// <summary>Emits one of the fixture's accepted reports and waits until the gateway has admitted it.</summary>
    private async Task EmitAsync(int index)
    {
        var report = Reports[index];
        gateway.Source.Emit(report);
        await using var observer = gateway.CreateSdkClient();
        await Eventually.TrueAsync(
            async () => (await observer.QueryCurrentReportsAsync([Rig1], Ct)).Items[0].Latest?.ObservationId == report["observationId"]!.ToString(),
            "the admitted report");
    }

    /// <summary>Lets a test hold a request or rewrite a successful JSON response of the real gateway.</summary>
    private sealed class Intercept : DelegatingHandler
    {
        public Intercept()
            : base(new SocketsHttpHandler())
        {
        }

        public Func<string, CancellationToken, Task>? Before { get; set; }

        public Action<string, JsonNode>? Rewrite { get; set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var path = request.RequestUri!.AbsolutePath;
            if (Before is { } before)
            {
                await before(path, cancellationToken);
            }

            if (Rewrite is null)
            {
                return await base.SendAsync(request, cancellationToken);
            }

            request.Headers.IfNoneMatch.Clear();
            var response = await base.SendAsync(request, cancellationToken);
            if (response.StatusCode == HttpStatusCode.OK)
            {
                var body = JsonNode.Parse(await response.Content.ReadAsStringAsync(cancellationToken))!;
                Rewrite(path, body);
                response.Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json");
                response.Headers.ETag = null;
            }

            return response;
        }
    }
}
