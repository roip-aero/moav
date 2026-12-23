using System.Collections.Immutable;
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
    public async Task ClientDisconnectCancelsStorageRead()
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
            }, "gateway readiness");
            using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(token);
            var request = client.GetAsync(new Uri("/api/v1/history/availability", UriKind.Relative), cancellation.Token);
            var readToken = await store.Reading.Task.WaitAsync(ProviderGatewayFactory.HangGuard, token);
            await cancellation.CancelAsync();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => request);
            Assert.True(readToken.IsCancellationRequested);
        }
        finally
        {
            directory.Delete(true);
        }
    }

    private sealed class BlockedCoverage(IHistoryStore store) : IHistoryStore
    {
        public TaskCompletionSource<CancellationToken> Reading { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public async Task<HistoryCoverage> GetCoverageAsync(ReceiptInterval interval, CancellationToken cancellationToken)
        {
            Reading.SetResult(cancellationToken);
            await Task.Delay(ProviderGatewayFactory.HangGuard, cancellationToken);
            throw new TimeoutException("Read was not cancelled.");
        }

        public Task<StoragePosition> WriteBatchAsync(ImmutableArray<AcceptedOccurrence> batch, CancellationToken cancellationToken) =>
            store.WriteBatchAsync(batch, cancellationToken);
        public Task<StoragePosition> GetPositionAsync(CancellationToken cancellationToken) => store.GetPositionAsync(cancellationToken);
        public Task<RecoveryPage> RecoverAsync(RecoveryRequest request, CancellationToken cancellationToken) => store.RecoverAsync(request, cancellationToken);
        public Task<RetentionResult> ApplyRetentionAsync(RetentionRequest request, CancellationToken cancellationToken) => store.ApplyRetentionAsync(request, cancellationToken);
        public Task SetPendingAsync(string observationRef, bool pending, CancellationToken cancellationToken) => store.SetPendingAsync(observationRef, pending, cancellationToken);
        public Task<ParentResult> LookupParentAsync(string observationRef, CancellationToken cancellationToken) => store.LookupParentAsync(observationRef, cancellationToken);
        public Task RecordLifecycleAsync(RecorderMarker marker, CancellationToken cancellationToken) => store.RecordLifecycleAsync(marker, cancellationToken);
        public Task RecordLossAsync(RecordingGap gap, CancellationToken cancellationToken) => store.RecordLossAsync(gap, cancellationToken);
        public Task<RecoveryPage> ReadRestorationAsync(RecoveryRequest request, CancellationToken cancellationToken) => store.ReadRestorationAsync(request, cancellationToken);
        public Task SaveCatalogAsync(CatalogManifest catalog, CancellationToken cancellationToken) => store.SaveCatalogAsync(catalog, cancellationToken);
        public Task<CatalogManifest?> GetCatalogAsync(string revision, CancellationToken cancellationToken) => store.GetCatalogAsync(revision, cancellationToken);
        public Task<RawPage<StreamKey, SignalObservation>> QuerySignalsAsync(RawQuery<StreamKey> query, CancellationToken cancellationToken) =>
            store.QuerySignalsAsync(query, cancellationToken);
        public Task<RawPage<ReportStreamKey, ReportObservation>> QueryReportsAsync(RawQuery<ReportStreamKey> query, CancellationToken cancellationToken) =>
            store.QueryReportsAsync(query, cancellationToken);
    }
}
