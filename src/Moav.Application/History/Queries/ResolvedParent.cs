using Moav.Application.History.Models;
using Moav.Contracts.Catalog;

namespace Moav.Application.History.Queries;

public interface IParentQuery
{
    Task<ResolvedParent> ResolveParentAsync(string observationRef, CancellationToken cancellationToken);
}

public sealed record ResolvedParent(ParentStatus Status, CommittedOccurrence? Item = null,
    ReportDescriptor? Definition = null, SchemaDescriptor? Schema = null)
{
    public static ResolvedParent From(CommittedOccurrence item, CatalogManifest catalog)
    {
        var report = item.Occurrence.Report;
        var definition = catalog.Reports.SingleOrDefault(d =>
            d.ProviderId == report.ProviderId && d.Id == report.ReportId && d.SchemaVersion == report.SchemaVersion);
        var schema = catalog.Schemas?.SingleOrDefault(s =>
            s.SchemaId == definition?.SchemaId && s.Version == report.SchemaVersion);
        if (catalog.Revision != report.CatalogRevision || definition is null || schema is null)
        {
            throw new InvalidDataException("Missing original report definition or schema.");
        }
        return new(ParentStatus.Committed, item, definition, schema);
    }
}
