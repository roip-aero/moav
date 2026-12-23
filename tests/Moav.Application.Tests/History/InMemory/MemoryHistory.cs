using System.Collections.Immutable;
using System.Globalization;
using Moav.Application.History.Contracts;
using Moav.Application.History.Models;
using Moav.Application.Tests.History.Contracts;

namespace Moav.Application.Tests.History.InMemory;

public sealed class MemoryHistoryTests : HistoryContract
{
    protected override IHistoryStore CreateStore() => new MemoryHistory();
}

internal sealed partial class MemoryHistory : IHistoryStore
{
    private readonly Lock gate = new();
    private readonly string lineage = Guid.NewGuid().ToString("N");
    private readonly SortedDictionary<long, AcceptedOccurrence> rows = [];
    private readonly HashSet<string> references = new(StringComparer.Ordinal);
    private long high;
    private long expiredThrough = -1;

    private StoragePosition Position(long order) => new(lineage, order.ToString(CultureInfo.InvariantCulture));

    private PositionStatus Resolve(StoragePosition position, out long order)
    {
        order = 0;
        if (position.Lineage != lineage)
        {
            return PositionStatus.Foreign;
        }
        if (!long.TryParse(position.Token, NumberStyles.None, CultureInfo.InvariantCulture, out order) ||
            order > high || Position(order) != position)
        {
            return PositionStatus.Invalid;
        }
        return order <= expiredThrough ? PositionStatus.Expired : PositionStatus.Available;
    }

    public Task<StoragePosition> GetPositionAsync(CancellationToken cancellationToken)
    {
        lock (gate)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return Task.FromResult(Position(high));
        }
    }

    public Task<StoragePosition> WriteBatchAsync(ImmutableArray<AcceptedOccurrence> batch, CancellationToken cancellationToken)
    {
        lock (gate)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var incoming = new HashSet<string>(StringComparer.Ordinal);
            foreach (var item in batch)
            {
                var report = item.Report;
                if (!catalogs.TryGetValue(report.CatalogRevision, out var catalog))
                {
                    throw new InvalidOperationException("Catalog revision is missing.");
                }
                var descriptor = catalog.Reports.SingleOrDefault(r => r.ProviderId == report.ProviderId && r.Id == report.ReportId);
                if (descriptor == null || descriptor.SchemaVersion != report.SchemaVersion ||
                    !catalog.Schemas!.Any(s => s.SchemaId == descriptor.SchemaId && s.Version == report.SchemaVersion))
                {
                    throw new InvalidOperationException("Report schema is missing.");
                }
                var declared = catalog.Signals.Where(s => s.ProviderId == report.ProviderId && s.ReportId == report.ReportId)
                    .Select(s => s.Id).ToHashSet(StringComparer.Ordinal);
                if (!declared.SetEquals(item.Signals.Select(s => s.SignalId)))
                {
                    throw new ArgumentException("Expected every declared signal exactly once.", nameof(batch));
                }
                if (references.Contains(item.Report.ObservationRef) || !incoming.Add(item.Report.ObservationRef))
                {
                    throw new ArgumentException("Duplicate observation reference.", nameof(batch));
                }
            }
            cancellationToken.ThrowIfCancellationRequested();
            foreach (var item in batch)
            {
                rows.Add(++high, item);
                references.Add(item.Report.ObservationRef);
                pending.Remove(item.Report.ObservationRef);
            }
            return Task.FromResult(Position(high));
        }
    }

    public Task<RecoveryPage> RecoverAsync(RecoveryRequest request, CancellationToken cancellationToken)
    {
        lock (gate)
        {
            cancellationToken.ThrowIfCancellationRequested();
            ArgumentOutOfRangeException.ThrowIfLessThan(request.Limit, 1);
            ArgumentOutOfRangeException.ThrowIfGreaterThan(request.Limit, 10_000);
            var status = Resolve(request.Through, out var end);
            long start = 0;
            if (status == PositionStatus.Available && request.After != null)
            {
                status = Resolve(request.After, out start);
                if (status == PositionStatus.Available && start > end)
                {
                    status = PositionStatus.Invalid;
                }
            }
            if (status != PositionStatus.Available)
            {
                return Task.FromResult(new RecoveryPage(status, request.Through, [], false));
            }
            var page = rows.Where(x => x.Key > start && x.Key <= end).Take(request.Limit + 1)
                .Select(x => new CommittedOccurrence(Position(x.Key), x.Value)).ToArray();
            return Task.FromResult(new RecoveryPage(status, request.Through, [.. page.Take(request.Limit)], page.Length > request.Limit));
        }
    }
}
