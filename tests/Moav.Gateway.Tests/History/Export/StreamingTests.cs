using System.Collections.Immutable;
using System.Net;
using System.Net.Http.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;
using Moav.Application.History.Contracts;
using Moav.Application.History.Models;
using Moav.Contracts.Catalog;
using Moav.Contracts.Identity;
using Moav.Contracts.Observations;
using Moav.Gateway.Tests.History.Api;
using Moav.Infrastructure.Sqlite;

namespace Moav.Gateway.Tests.History.Export;

public sealed class StreamingTests : IDisposable
{
    private readonly DirectoryInfo directory = Directory.CreateTempSubdirectory();
    public void Dispose() => directory.Delete(true);

    [Theory]
    [InlineData("cancel")]
    [InlineData("retain")]
    [InlineData("writeFailure")]
    [InlineData("unrelated")]
    [InlineData("commit")]
    public async Task BlockedDestinationBoundsReadsAndProtectsBoundary(string action)
    {
        var token = TestContext.Current.CancellationToken;
        using var sqlite = new SqliteHistoryStore(Path.Combine(directory.FullName, "blocked.db"));
        var store = new MeteredStore(sqlite);
        var gate = new Gate();
        await using var factory = new ScriptedGatewayFactory(new(Fixtures.Catalog()), new() { ["History:Enabled"] = "true" })
        { Clock = new FakeTimeProvider(DateTimeOffset.UnixEpoch.AddSeconds(610)) };
        await using var host = factory.WithWebHostBuilder(builder => builder.ConfigureTestServices(services =>
            services.AddSingleton<IHistoryStore>(store).AddSingleton<IStartupFilter>(gate)));
        using var client = host.CreateClient();
        await Eventually.TrueAsync(async () =>
        {
            using var ready = await client.GetAsync(new Uri("/health/ready", UriKind.Relative), token);
            return ready.IsSuccessStatusCode;
        }, "ready", ProviderGatewayFactory.StartupGuard);
        await store.SaveCatalogAsync(HistoryApiTests.Catalog("r1"), token);
        await store.WriteBatchAsync([.. Enumerable.Range(1, 600).Select(HistoryApiTests.Sample)], token);
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(token);
        Task<HttpResponseMessage> Start(CancellationToken ct) => client.PostAsJsonAsync(new Uri("/api/v1/history/export", UriKind.Relative),
            new
            {
                format = "csv",
                streams = new[] { new { providerId = "test.one", entityId = "a", signalId = "test.number" } },
                from = action == "unrelated" ? "1970-01-01T00:01:41Z" : "1970-01-01T00:00:00Z",
                to = "1970-01-01T00:12:00Z"
            }, ct);
        var both = new[] { Start(cancellation.Token), Start(cancellation.Token) };
        await gate.Blocked.Task.WaitAsync(ProviderGatewayFactory.HangGuard, token);
        // Each response has delivered its header and is blocked writing its first row.
        // One scalar probe and at most one 256-row page per request.
        Assert.InRange(store.Rows, 2, 514);
        using var excess = await Start(token);
        Assert.Equal(HttpStatusCode.TooManyRequests, excess.StatusCode);
        Assert.NotNull(excess.Headers.RetryAfter);
        Assert.Contains("HISTORY_EXPORT_LIMIT", await excess.Content.ReadAsStringAsync(token), StringComparison.Ordinal);
        if (action == "cancel")
        {
            await cancellation.CancelAsync();
            foreach (var pending in both)
            {
                await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending);
            }
            await gate.Exited.Task.WaitAsync(ProviderGatewayFactory.HangGuard, token);
            gate.Reset();
            var retries = new[] { Start(token), Start(token) };
            await gate.Blocked.Task.WaitAsync(ProviderGatewayFactory.HangGuard, token);
            gate.Resume.SetResult();
            foreach (var retry in retries)
            {
                using var success = await retry;
                success.EnsureSuccessStatusCode();
            }
        }
        else if (action is "retain" or "writeFailure")
        {
            if (action == "retain")
            {
                await store.ApplyRetentionAsync(new(DateTimeOffset.UnixEpoch.AddSeconds(401), UnderPressure: true), token);
                gate.Resume.SetResult();
            }
            else
            {
                gate.Resume.SetException(new IOException("Synthetic destination failure after the CSV header."));
            }
            foreach (var pending in both)
            {
                await Assert.ThrowsAsync<HttpRequestException>(() => pending);
            }
        }
        else
        {
            if (action == "unrelated")
            {
                await store.ApplyRetentionAsync(new(DateTimeOffset.UnixEpoch.AddSeconds(101)), token);
            }
            var late = HistoryApiTests.Sample(601);
            var source = DateTimeOffset.UnixEpoch.AddSeconds(400);
            await store.WriteBatchAsync([new(late.Report with { SourceTimestamp = source },
                [late.Signals[0] with { SourceTimestamp = source, EffectiveTimestamp = source }])], token);
            gate.Resume.SetResult();
            foreach (var pending in both)
            {
                using var response = await pending;
                var rows = (await response.Content.ReadAsStringAsync(token)).Split("\r\n", StringSplitOptions.RemoveEmptyEntries);
                Assert.Equal(action == "unrelated" ? 501 : 601, rows.Length);
                Assert.Contains("ref-600", rows[^1], StringComparison.Ordinal);
            }
        }
    }

    private sealed class Gate : IStartupFilter
    {
        private int blocked;
        private int exited;
        public TaskCompletionSource Blocked { get; private set; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Exited { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Resume { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public void Reset()
        {
            blocked = 0;
            Blocked = new(TaskCreationOptions.RunContinuationsAsynchronously);
        }
        public Action<IApplicationBuilder> Configure(Action<IApplicationBuilder> next) => app =>
        {
            app.Use(async (context, run) =>
            {
                if (context.Request.Path.Value?.EndsWith("/export", StringComparison.Ordinal) != true)
                {
                    await run(context);
                    return;
                }
                var body = context.Response.Body;
                await using var output = new BlockedStream(body, this);
                context.Response.Body = output;
                try
                {
                    await run(context);
                }
                finally
                {
                    context.Response.Body = body;
                    if (output.Waited && Interlocked.Increment(ref exited) == 2)
                    {
                        Exited.TrySetResult();
                    }
                }
            });
            next(app);
        };

        private sealed class BlockedStream(Stream body, Gate gate) : MemoryStream
        {
            private int writes;
            public bool Waited { get; private set; }
            public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
            {
                if (++writes == 2)
                {
                    Waited = true;
                    if (Interlocked.Increment(ref gate.blocked) == 2)
                    {
                        gate.Blocked.TrySetResult();
                    }
                    await gate.Resume.Task.WaitAsync(ProviderGatewayFactory.HangGuard, cancellationToken);
                }
                await body.WriteAsync(buffer, cancellationToken);
            }
            public override Task FlushAsync(CancellationToken cancellationToken) => body.FlushAsync(cancellationToken);
        }
    }

    private sealed class MeteredStore(IHistoryStore store) : IHistoryStore
    {
        public int Rows;
        public async Task<RawPage<StreamKey, SignalObservation>> QuerySignalsAsync(RawQuery<StreamKey> query, CancellationToken cancellationToken)
        {
            var page = await store.QuerySignalsAsync(query, cancellationToken);
            Interlocked.Add(ref Rows, page.Series.Sum(s => s.Items.Length));
            return page;
        }
        public Task<HistoryCoverage> GetCoverageAsync(ReceiptInterval interval, CancellationToken cancellationToken) =>
            store.GetCoverageAsync(interval, cancellationToken);
        public Task<StoragePosition> WriteBatchAsync(ImmutableArray<AcceptedOccurrence> batch, CancellationToken cancellationToken) =>
            store.WriteBatchAsync(batch, cancellationToken);
        public Task<StoragePosition> GetPositionAsync(CancellationToken cancellationToken) => store.GetPositionAsync(cancellationToken);
        public Task<RecoveryPage> RecoverAsync(RecoveryRequest request, CancellationToken cancellationToken) => store.RecoverAsync(request, cancellationToken);
        public Task<long> GetRetentionGenerationAsync(CancellationToken cancellationToken) => store.GetRetentionGenerationAsync(cancellationToken);
        public Task<RetentionResult> ApplyRetentionAsync(RetentionRequest request, CancellationToken cancellationToken) => store.ApplyRetentionAsync(request, cancellationToken);
        public Task SetPendingAsync(string observationRef, bool pending, CancellationToken cancellationToken) => store.SetPendingAsync(observationRef, pending, cancellationToken);
        public Task<ParentResult> LookupParentAsync(string observationRef, CancellationToken cancellationToken) => store.LookupParentAsync(observationRef, cancellationToken);
        public Task RecordLifecycleAsync(RecorderMarker marker, CancellationToken cancellationToken) => store.RecordLifecycleAsync(marker, cancellationToken);
        public Task RecordLossAsync(RecordingGap gap, CancellationToken cancellationToken) => store.RecordLossAsync(gap, cancellationToken);
        public Task<RecoveryPage> ReadRestorationAsync(RecoveryRequest request, CancellationToken cancellationToken) => store.ReadRestorationAsync(request, cancellationToken);
        public Task SaveCatalogAsync(CatalogManifest catalog, CancellationToken cancellationToken) => store.SaveCatalogAsync(catalog, cancellationToken);
        public Task<CatalogManifest?> GetCatalogAsync(string revision, CancellationToken cancellationToken) => store.GetCatalogAsync(revision, cancellationToken);
        public Task<RawPage<ReportStreamKey, ReportObservation>> QueryReportsAsync(RawQuery<ReportStreamKey> query, CancellationToken cancellationToken) =>
            store.QueryReportsAsync(query, cancellationToken);
    }
}
