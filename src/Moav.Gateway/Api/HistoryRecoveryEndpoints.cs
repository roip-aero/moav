using System.Globalization;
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

    private static async Task<IResult> ParentAsync(HttpContext context, string observationRef, GatewayRuntime gateway,
        HistoryRuntime runtime, CancellationToken token)
    {
        if (string.IsNullOrWhiteSpace(observationRef))
        {
            return ApiProblems.Validation(context, "Supply an observation reference.");
        }
        var pending = AwaitingCommit(gateway, runtime, observationRef);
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

    // Live publication precedes Offer. Check the session's contiguous queue suffix
    // before opening the durable snapshot, which always wins a race with a flush.
    private static bool AwaitingCommit(GatewayRuntime gateway, HistoryRuntime runtime, string reference)
    {
        if (gateway.Data is not { } data)
        {
            return false;
        }
        var prefix = $"occ-{gateway.GatewaySessionId}-";
        if (!reference.StartsWith(prefix, StringComparison.Ordinal) ||
            !long.TryParse(reference.AsSpan(prefix.Length), NumberStyles.None, CultureInfo.InvariantCulture, out var sequence) ||
            reference != prefix + sequence.ToString(CultureInfo.InvariantCulture))
        {
            return false;
        }
        var highest = data.Live.CommittedSequence;
        if (sequence <= 0 || sequence > highest)
        {
            return false;
        }
        var status = runtime.Recorder!.Status;
        if (data.Processor.Counters.Rejected == 0)
        {
            // Evictions can separate the in-flight batch from the queued suffix.
            return sequence > status.Accepted - status.Depth ||
                (status.Lost == 0 && sequence > status.Committed);
        }
        if (sequence == highest && (status.Depth > 0 || status.InFlight > 0 && status.Lost == 0))
        {
            return true;
        }
        if (status.Lost != 0 || status.Depth + status.InFlight == 0)
        {
            return false;
        }
        var manifest = data.Catalog.Manifest;
        foreach (var report in manifest.Reports)
        {
            bool Matches(string? entity) => data.Live.QueryReportArrival(report.ProviderId, entity, report.Id)?.ObservationRef == reference;
            if (report.EntityScoped ? manifest.Entities.Any(e => e.ProviderId == report.ProviderId && Matches(e.Id)) : Matches(null))
            {
                return true;
            }
        }
        return false;
    }
}
