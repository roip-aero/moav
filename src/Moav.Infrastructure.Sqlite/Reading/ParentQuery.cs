using Moav.Application.History.Models;
using Moav.Application.History.Queries;

namespace Moav.Infrastructure.Sqlite;

public sealed partial class SqliteHistoryStore : IParentQuery
{
    public Task<ResolvedParent> ResolveParentAsync(string observationRef, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(observationRef);
        return ReadAsync(tx =>
        {
            // Capture pending before establishing the snapshot so a concurrent commit
            // followed by clearing pending cannot make a known reference disappear.
            var waiting = pending.ContainsKey(observationRef);
            using var lookup = Query(tx, "SELECT position FROM identities WHERE ref=$ref", ("$ref", observationRef));
            if (lookup.ExecuteScalar() is not long order)
            {
                return new ResolvedParent(waiting ? ParentStatus.Pending : ParentStatus.Unknown);
            }
            var item = Load(tx, Boundary(tx), order - 1, order, 1, cancellationToken).Items.SingleOrDefault();
            if (item is null)
            {
                return new ResolvedParent(ParentStatus.Expired);
            }
            var manifest = Catalog(tx, item.Occurrence.Report.CatalogRevision)
                ?? throw new InvalidDataException("Missing recorded catalog revision.");
            return ResolvedParent.From(item, manifest);
        }, cancellationToken);
    }
}
