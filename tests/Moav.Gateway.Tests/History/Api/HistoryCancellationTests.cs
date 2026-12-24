using System.Collections.Immutable;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Moav.Application.History.Contracts;
using Moav.Application.History.Models;
using Moav.Contracts.Catalog;
using Moav.Contracts.Identity;
using Moav.Contracts.Observations;
using Moav.Infrastructure.Sqlite;

namespace Moav.Gateway.Tests.History.Api;

public sealed class HistoryCancellationTests
{
    [Fact]
    public async Task SixteenBlockedReadsShareTheCeilingAndReleasePermitsOnDisconnect()
    {
        var directory = Directory.CreateTempSubdirectory();
        try
        {
            var token = TestContext.Current.CancellationToken;
            using var sqlite = new SqliteHistoryStore(Path.Combine(directory.FullName, "cancel.sqlite"));
            var store = new BlockedCoverage(sqlite);
            await using var factory = new ScriptedGatewayFactory(new(Fixtures.Catalog()), new() { ["History:Enabled"] = "true" });
            await using var host = factory.WithWebHostBuilder(builder =>
                builder.ConfigureTestServices(services => services.AddSingleton<IHistoryStore>(store)));
            using var client = host.CreateClient();
            await Eventually.TrueAsync(async () =>
            {
                using var ready = await client.GetAsync(new Uri("/health/ready", UriKind.Relative), token);
                return ready.IsSuccessStatusCode;
            }, "gateway readiness", ProviderGatewayFactory.StartupGuard);
            using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(token);
            var route = new Uri("/api/v1/history/availability", UriKind.Relative);
            var blocked = Enumerable.Range(0, 16).Select(_ => client.GetAsync(route, cancellation.Token)).ToArray();
            await store.Full.Task.WaitAsync(ProviderGatewayFactory.HangGuard, token);
            using var excess = await client.PostAsJsonAsync(new Uri("/api/v1/history/reports/query", UriKind.Relative),
                new
                {
                    streams = new[] { new { providerId = "test.one", entityId = "a", reportId = "test.packet" } },
                    from = "1970-01-01T00:00:00Z",
                    to = "1970-01-01T00:00:08Z"
                }, token);
            Assert.Equal(HttpStatusCode.TooManyRequests, excess.StatusCode);
            Assert.NotNull(excess.Headers.RetryAfter);
            Assert.Equal("HISTORY_QUERY_LIMIT", (await excess.Content.ReadFromJsonAsync<JsonNode>(token))!["code"]!.ToString());
            await cancellation.CancelAsync();
            foreach (var request in blocked)
            {
                await Assert.ThrowsAnyAsync<OperationCanceledException>(() => request);
            }
            await Eventually.TrueAsync(async () =>
            {
                using var retry = await client.GetAsync(route, token);
                return retry.IsSuccessStatusCode;
            }, "permit released after cancellation");
        }
        finally
        {
            directory.Delete(true);
        }
    }

    [Fact]
    public async Task RetentionBetweenCoverageAndRawReadRetriesWithFreshMetadata()
    {
        var directory = Directory.CreateTempSubdirectory();
        try
        {
            var token = TestContext.Current.CancellationToken;
            using var sqlite = new SqliteHistoryStore(Path.Combine(directory.FullName, "race.sqlite"));
            var store = new BlockedCoverage(sqlite, trim: true);
            await using var factory = new ScriptedGatewayFactory(new(Fixtures.Catalog()), new() { ["History:Enabled"] = "true" });
            await using var host = factory.WithWebHostBuilder(builder =>
                builder.ConfigureTestServices(services => services.AddSingleton<IHistoryStore>(store)));
            using var client = host.CreateClient();
            await Eventually.TrueAsync(async () =>
            {
                using var ready = await client.GetAsync(new Uri("/health/ready", UriKind.Relative), token);
                return ready.IsSuccessStatusCode;
            }, "gateway readiness", ProviderGatewayFactory.StartupGuard);
            await sqlite.SaveCatalogAsync(HistoryApiTests.Catalog("r1"), token);
            await sqlite.SaveCatalogAsync(HistoryApiTests.Catalog("r2"), token);
            await sqlite.WriteBatchAsync([.. HistoryApiTests.Golden()], token);
            using var body = new StringContent("""
                {"streams":[{"providerId":"test.one","entityId":"a","signalId":"test.number"}],
                 "from":"1970-01-01T00:00:00Z","to":"1970-01-01T00:00:08Z"}
                """, System.Text.Encoding.UTF8, "application/json");
            using var response = await client.PostAsync(new Uri("/api/v1/history/signals/query", UriKind.Relative), body, token);
            response.EnsureSuccessStatusCode();
            var json = System.Text.Json.JsonElement.Parse(await response.Content.ReadAsStringAsync(token));
            Assert.Equal("1970-01-01T00:00:02.0000000Z", json.GetProperty("metadata").GetProperty("available").GetProperty("from").GetString());
        }
        finally
        {
            directory.Delete(true);
        }
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(false, true, true)]
    public async Task AggregateScanPinsFirstBoundaryAndHonorsCancellation(bool cancel, bool trim, bool unrelated = false)
    {
        var directory = Directory.CreateTempSubdirectory();
        try
        {
            var token = TestContext.Current.CancellationToken;
            using var sqlite = new SqliteHistoryStore(Path.Combine(directory.FullName, "scan.sqlite"));
            var store = new BlockedCoverage(sqlite, scan: true);
            await using var factory = new ScriptedGatewayFactory(new(Fixtures.Catalog()), new() { ["History:Enabled"] = "true" });
            await using var host = factory.WithWebHostBuilder(builder =>
                builder.ConfigureTestServices(services => services.AddSingleton<IHistoryStore>(store)));
            using var client = host.CreateClient();
            await Eventually.TrueAsync(async () =>
            {
                using var ready = await client.GetAsync(new Uri("/health/ready", UriKind.Relative), token);
                return ready.IsSuccessStatusCode;
            }, "gateway readiness", ProviderGatewayFactory.StartupGuard);
            await sqlite.SaveCatalogAsync(HistoryApiTests.Catalog("r1"), token);
            if (unrelated)
            {
                await sqlite.WriteBatchAsync([HistoryApiTests.Sample(1)], token);
            }
            var boundary = await sqlite.WriteBatchAsync([HistoryApiTests.Sample(unrelated ? 4 : 1), HistoryApiTests.Sample(2)], token);
            using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(token);
            var request = client.PostAsJsonAsync(new Uri("/api/v1/history/signals/query", UriKind.Relative), new
            {
                streams = new[] { new { providerId = "test.one", entityId = "a", signalId = "test.number" } },
                from = unrelated ? "1970-01-01T00:00:02Z" : "1970-01-01T00:00:00Z",
                to = "1970-01-01T00:00:08Z",
                mode = "numericBuckets",
                bucketWidthMs = 8000,
                limit = 1
            }, cancellation.Token);
            await store.Full.Task.WaitAsync(ProviderGatewayFactory.HangGuard, token);
            if (cancel)
            {
                await cancellation.CancelAsync();
                await Assert.ThrowsAnyAsync<OperationCanceledException>(() => request);
                await store.Cancelled.Task.WaitAsync(ProviderGatewayFactory.HangGuard, token);
                return;
            }
            await sqlite.WriteBatchAsync([HistoryApiTests.Sample(3)], token);
            if (trim)
            {
                await sqlite.ApplyRetentionAsync(new(DateTimeOffset.UnixEpoch.AddSeconds(2)), token);
            }
            store.Resume.SetResult();
            using var response = await request;
            if (trim && !unrelated)
            {
                Assert.Equal(HttpStatusCode.Gone, response.StatusCode);
                return;
            }
            response.EnsureSuccessStatusCode();
            var result = (await response.Content.ReadFromJsonAsync<JsonNode>(token))!;
            Assert.Equal(boundary.Token, result["metadata"]!["committedPosition"]!["token"]!.ToString());
            Assert.Equal(2, result["items"]![0]!["buckets"]![0]!["totalCount"]!.GetValue<int>());
        }
        finally
        {
            directory.Delete(true);
        }
    }

    private sealed class BlockedCoverage(IHistoryStore store, bool trim = false, bool scan = false) : IHistoryStore
    {
        private int reads;
        public TaskCompletionSource Full { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Resume { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Cancelled { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public async Task<HistoryCoverage> GetCoverageAsync(ReceiptInterval interval, CancellationToken cancellationToken)
        {
            if (scan)
            {
                return await store.GetCoverageAsync(interval, cancellationToken);
            }
            if (trim)
            {
                var coverage = await store.GetCoverageAsync(interval, cancellationToken);
                await store.ApplyRetentionAsync(new(DateTimeOffset.UnixEpoch.AddSeconds(2)), cancellationToken);
                return coverage;
            }
            int count = Interlocked.Increment(ref reads);
            if (count > 16)
            {
                return await store.GetCoverageAsync(interval, cancellationToken);
            }
            if (count == 16)
            {
                Full.SetResult();
            }
            await Task.Delay(ProviderGatewayFactory.HangGuard, cancellationToken);
            throw new TimeoutException("Read was not cancelled.");
        }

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
        public async Task<RawPage<StreamKey, SignalObservation>> QuerySignalsAsync(RawQuery<StreamKey> query, CancellationToken cancellationToken)
        {
            if (scan && query.After != null)
            {
                Full.TrySetResult();
                // A separate registration can be disposed by the cancelled wait's
                // continuation before cancellation dispatch reaches that callback.
                try
                {
                    await Resume.Task.WaitAsync(ProviderGatewayFactory.HangGuard, cancellationToken);
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    Cancelled.TrySetResult();
                    throw;
                }
            }
            return await store.QuerySignalsAsync(query, cancellationToken);
        }
        public Task<RawPage<ReportStreamKey, ReportObservation>> QueryReportsAsync(RawQuery<ReportStreamKey> query, CancellationToken cancellationToken) =>
            store.QueryReportsAsync(query, cancellationToken);
    }
}
