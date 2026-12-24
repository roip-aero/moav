using Moav.Application.History.Models;
using Moav.Application.History.Queries;
using Moav.Contracts.Errors;
using Moav.Contracts.History;
using Moav.Gateway.Runtime;

namespace Moav.Gateway.Api;

internal static partial class HistoryEndpoints
{
    private static HistoryOccurrence Occurrence(CommittedOccurrence item) =>
        new(Position(item.Position), item.Occurrence.Report, item.Occurrence.Signals);

    private static async Task<IResult> RecoverAsync(HttpContext context, RecoveryQuery query, CancellationToken token)
    {
        static bool Valid(HistoryPosition? p) => !string.IsNullOrWhiteSpace(p?.Lineage) && !string.IsNullOrWhiteSpace(p.Token);
        if (!Valid(query.After) || (query.Through is not null && !Valid(query.Through)))
        {
            return ApiProblems.Validation(context, "Supply a durable position with lineage and token.", HistoryErrors.InvalidCheckpoint);
        }
        if (query.Limit is < 1 or > 10000)
        {
            return ApiProblems.Validation(context, "Specify a limit from 1 to 10000.");
        }
        var store = Store(context);
        var through = query.Through is { } end ? new StoragePosition(end.Lineage, end.Token)
            : await store.GetPositionAsync(token).ConfigureAwait(false);
        var page = await store.RecoverAsync(new(new(query.After.Lineage, query.After.Token), through, query.Limit), token).ConfigureAwait(false);
        return page.Status switch
        {
            PositionStatus.Available => Results.Ok(new RecoveryResult(Position(page.Through), [.. page.Items.Select(Occurrence)], page.HasMore)),
            PositionStatus.Foreign => ApiProblems.Create(context, 409, HistoryErrors.ForeignCheckpoint, "Storage lineage changed.", "Take a new snapshot."),
            PositionStatus.Expired => ApiProblems.Create(context, 410, HistoryErrors.ExpiredCheckpoint, "Checkpoint expired.", "Take a new snapshot."),
            _ => ApiProblems.Validation(context, "Invalid or reversed recovery positions.", HistoryErrors.InvalidCheckpoint)
        };
    }

    private static async Task<IResult> ParentAsync(HttpContext context, string observationRef,
        HistoryRuntime runtime, CancellationToken token)
    {
        if (string.IsNullOrWhiteSpace(observationRef))
        {
            return ApiProblems.Validation(context, "Supply an observation reference.");
        }
        var pending = runtime.IsPending(observationRef);
        var store = Store(context);
        ResolvedParent parent;
        if (store is IParentQuery reader)
        {
            parent = await reader.ResolveParentAsync(observationRef, token).ConfigureAwait(false);
        }
        else
        {
            var lookup = await store.LookupParentAsync(observationRef, token).ConfigureAwait(false);
            parent = lookup.Item is { } item
                ? ResolvedParent.From(item, await store.GetCatalogAsync(item.Occurrence.Report.CatalogRevision, token).ConfigureAwait(false)
                    ?? throw new InvalidDataException("Missing recorded catalog."))
                : new(lookup.Status);
        }
        return parent.Status switch
        {
            ParentStatus.Committed => Results.Ok(new HistoryParent(Occurrence(parent.Item!), parent.Definition!, parent.Schema!)),
            ParentStatus.Expired => ApiProblems.Create(context, 410, HistoryErrors.Expired, "Parent expired.", "Retention removed this occurrence."),
            ParentStatus.Unknown when !pending => ApiProblems.Create(context, 404, HistoryErrors.Unknown, "Unknown parent.", "No such observation is known."),
            _ => ApiProblems.Create(context, 409, HistoryErrors.Pending, "Parent pending.", "Retry after recording catches up.")
        };
    }
}
