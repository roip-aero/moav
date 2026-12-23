using System.Text.Json;
using Moav.Application.History.Models;
using Moav.Contracts.Catalog;

namespace Moav.Application.Tests.History.InMemory;

internal sealed partial class MemoryHistory
{
    private readonly Dictionary<string, CatalogManifest> catalogs = new(StringComparer.Ordinal);
    private readonly HashSet<string> pending = new(StringComparer.Ordinal);
    private readonly List<RecordingGap> gaps = [];
    private readonly List<ReceiptInterval> covered = [];
    private RecorderMarker? active;

    public Task SaveCatalogAsync(CatalogManifest catalog, CancellationToken cancellationToken)
    {
        lock (gate)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (catalog.Schemas == null)
            {
                throw new ArgumentException("A storage snapshot must include schemas.", nameof(catalog));
            }
            if (catalogs.TryGetValue(catalog.Revision, out var existing) &&
                !JsonElement.DeepEquals(JsonSerializer.SerializeToElement(existing), JsonSerializer.SerializeToElement(catalog)))
            {
                throw new InvalidOperationException("Catalog revision already has different definitions.");
            }
            catalogs.TryAdd(catalog.Revision, catalog);
            return Task.CompletedTask;
        }
    }

    public Task<CatalogManifest?> GetCatalogAsync(string revision, CancellationToken cancellationToken)
    {
        lock (gate)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return Task.FromResult(catalogs.GetValueOrDefault(revision));
        }
    }

    public Task<RecoveryPage> ReadRestorationAsync(RecoveryRequest request, CancellationToken cancellationToken) =>
        RecoverAsync(request, cancellationToken);

    public Task SetPendingAsync(string observationRef, bool pending, CancellationToken cancellationToken)
    {
        lock (gate)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (pending && !references.Contains(observationRef))
            {
                this.pending.Add(observationRef);
            }
            else
            {
                this.pending.Remove(observationRef);
            }
            return Task.CompletedTask;
        }
    }

    public Task<ParentResult> LookupParentAsync(string observationRef, CancellationToken cancellationToken)
    {
        lock (gate)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var row = rows.FirstOrDefault(x => x.Value.Report.ObservationRef == observationRef);
            if (row.Value != null)
            {
                return Task.FromResult(new ParentResult(ParentStatus.Committed, new(Position(row.Key), row.Value)));
            }
            var status = references.Contains(observationRef) ? ParentStatus.Expired :
                pending.Contains(observationRef) ? ParentStatus.Pending : ParentStatus.Unknown;
            return Task.FromResult(new ParentResult(status));
        }
    }

    private ReceiptInterval? Available()
    {
        if (rows.Count == 0)
        {
            return null;
        }
        var times = rows.Values.Select(x => x.Report.ReceivedTimestamp);
        return new(times.Min(), times.Max().AddTicks(1));
    }

    public Task<RetentionResult> ApplyRetentionAsync(RetentionRequest request, CancellationToken cancellationToken)
    {
        lock (gate)
        {
            cancellationToken.ThrowIfCancellationRequested();
            ArgumentOutOfRangeException.ThrowIfLessThan(request.Limit, 1);
            ArgumentOutOfRangeException.ThrowIfGreaterThan(request.Limit, 10_000);
            var oldest = rows.Where(x => x.Value.Report.ReceivedTimestamp < request.ReceivedBefore)
                .OrderBy(x => x.Value.Report.ReceivedTimestamp).Take(request.Limit + 1).ToArray();
            cancellationToken.ThrowIfCancellationRequested();
            foreach (var (order, occurrence) in oldest.Take(request.Limit))
            {
                rows.Remove(order);
                expiredThrough = Math.Max(expiredThrough, order);
                var time = occurrence.Report.ReceivedTimestamp;
                gaps.Add(new(new(time, time.AddTicks(1)), request.UnderPressure ? "diskPressure" : "retention",
                    false, 1, occurrence.Report.ProviderId));
            }
            // If retention consumed the high-water mark, issue a fresh empty boundary for new readers.
            if (expiredThrough == high)
            {
                high++;
            }
            return Task.FromResult(new RetentionResult(Math.Min(oldest.Length, request.Limit), oldest.Length > request.Limit,
                Available(), new(0, 0, 0)));
        }
    }

    public Task RecordLifecycleAsync(RecorderMarker marker, CancellationToken cancellationToken)
    {
        lock (gate)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!Enum.IsDefined(marker.Event) || marker.ReceiptTime.Offset != TimeSpan.Zero)
            {
                throw new ArgumentException("Invalid recorder marker.", nameof(marker));
            }
            if (marker.Event != RecorderEvent.Started)
            {
                if (active == null || active.GatewaySessionId != marker.GatewaySessionId || marker.ReceiptTime < active.ReceiptTime)
                {
                    throw new InvalidOperationException("No matching recorder start.");
                }
                if (marker.ReceiptTime > active.ReceiptTime)
                {
                    covered.Add(new(active.ReceiptTime, marker.ReceiptTime));
                }
            }
            active = marker.Event == RecorderEvent.Stopped ? null : marker;
            return Task.CompletedTask;
        }
    }

    public Task RecordLossAsync(RecordingGap gap, CancellationToken cancellationToken)
    {
        lock (gate)
        {
            cancellationToken.ThrowIfCancellationRequested();
            gaps.Add(gap);
            return Task.CompletedTask;
        }
    }

    public Task<HistoryCoverage> GetCoverageAsync(ReceiptInterval interval, CancellationToken cancellationToken)
    {
        lock (gate)
        {
            cancellationToken.ThrowIfCancellationRequested();
            bool Overlaps(ReceiptInterval range) => range.From < interval.To && range.To > interval.From;
            var losses = gaps.Where(g => Overlaps(g.Interval)).ToArray();
            var evidence = covered.Where(Overlaps).OrderBy(x => x.From).ToArray();
            var through = interval.From;
            foreach (var range in evidence)
            {
                if (range.From <= through && range.To > through)
                {
                    through = range.To;
                }
            }
            var status = losses.Any(g => g.Uncertain) ? CoverageStatus.Unknown :
                losses.Length != 0 ? CoverageStatus.Partial :
                through >= interval.To ? CoverageStatus.Complete : CoverageStatus.Unknown;
            return Task.FromResult(new HistoryCoverage(interval, status, Position(high), Available(), [.. losses], [.. evidence]));
        }
    }
}
