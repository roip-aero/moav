using Moav.Application.Catalog;
using Moav.Application.History.Contracts;
using Moav.Application.History.Models;
using Moav.Application.Live;
using Moav.Contracts.Catalog;
using Moav.Contracts.Observations;
using Moav.Domain.Catalog;

namespace Moav.Application.History.Restoration;

/// <summary>Builds current state privately at a fixed storage boundary, without ingestion or subscribers.</summary>
public static class CurrentStateRestoration
{
    public static async Task<LiveState> RestoreAsync(IHistoryStore store, CompiledCatalog catalog,
        TimeProvider time, IngestionOptions options, string gatewaySessionId, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(store);
        var live = new LiveState(catalog, time, options);
        var through = await store.GetPositionAsync(cancellationToken).ConfigureAwait(false);
        StoragePosition? after = null;
        string? previousGateway = null;
        string? revision = null;
        CompatibleStreams? allowed = null;
        long order = 0;
        while (true)
        {
            var page = await store.ReadRestorationAsync(new(after, through, 256), cancellationToken).ConfigureAwait(false);
            if (page.Status != PositionStatus.Available || (page.HasMore && page.Items.IsEmpty))
            {
                throw new InvalidOperationException("Restoration boundary unavailable.");
            }
            foreach (var item in page.Items)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var occurrence = item.Occurrence;
                var report = occurrence.Report;
                if (previousGateway != report.GatewaySessionId)
                {
                    live.ResetSessionFences();
                    previousGateway = report.GatewaySessionId;
                }
                if (revision != report.CatalogRevision)
                {
                    revision = report.CatalogRevision;
                    var previous = await store.GetCatalogAsync(revision, cancellationToken).ConfigureAwait(false);
                    allowed = previous is null ? null : new CompatibleStreams(previous, catalog.Manifest);
                }
                if (allowed is null || !allowed.Reports.Contains((report.ProviderId, report.ReportId)) ||
                    !catalog.TryGetReport(report.ProviderId, report.ReportId, out var plan) ||
                    plan.Descriptor.EntityScoped != (report.EntityId is not null) ||
                    (report.EntityId is not null && !catalog.HasEntity(report.ProviderId, report.EntityId)))
                {
                    continue;
                }

                // Use durable traversal order, never compare sequence numbers across gateway sessions.
                // Commit reuses the live synthetic fence and eligibility rules. No processor or recorder runs.
                order++;
                var origin = new RestoredFrom(report.GatewaySessionId, report.IngestionSequence);
                var parent = report with { GatewaySessionId = gatewaySessionId, IngestionSequence = order, RestoredFrom = origin };
                var children = occurrence.Signals.Where(s => allowed.Signals.Contains((s.ProviderId, s.SignalId)))
                    .Select(s => s with { GatewaySessionId = gatewaySessionId, IngestionSequence = order, RestoredFrom = origin });
                live.Commit(parent, [.. children], occurrence.SyntheticSessionGeneration);
            }
            if (!page.HasMore)
            {
                live.CompleteRestoration();
                return live;
            }
            after = page.Items[^1].Position;
        }
    }

    private sealed class CompatibleStreams
    {
        public HashSet<(string Provider, string Id)> Reports { get; } = [];
        public HashSet<(string Provider, string Id)> Signals { get; } = [];

        public CompatibleStreams(CatalogManifest previous, CatalogManifest active)
        {
            if (CatalogCompatibility.Check(previous, active).Count == 0)
            {
                Reports.UnionWith(active.Reports.Select(r => (r.ProviderId, r.Id)));
                Signals.UnionWith(active.Signals.Select(s => (s.ProviderId, s.Id)));
                return;
            }

            // Scope each comparison so a changed unit or schema cannot suppress unrelated streams.
            foreach (var report in active.Reports)
            {
                var candidate = active with
                {
                    Reports = [report],
                    Signals = [],
                    Schemas = [.. (active.Schemas ?? []).Where(s => s.SchemaId == report.SchemaId && s.Version == report.SchemaVersion)]
                };
                if (CatalogCompatibility.Check(previous, candidate).Count == 0)
                {
                    Reports.Add((report.ProviderId, report.Id));
                }
            }
            foreach (var signal in active.Signals)
            {
                var candidate = active with { Reports = [], Signals = [signal], Schemas = [] };
                if (CatalogCompatibility.Check(previous, candidate).Count == 0)
                {
                    Signals.Add((signal.ProviderId, signal.Id));
                }
            }
        }
    }
}
