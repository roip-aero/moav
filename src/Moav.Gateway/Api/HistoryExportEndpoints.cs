using Moav.Application.History.Export;
using Moav.Application.History.Models;
using Moav.Contracts.Catalog;
using Moav.Contracts.Errors;
using Moav.Contracts.History;
using Moav.Contracts.Identity;
using Moav.Gateway.Runtime;

namespace Moav.Gateway.Api;

internal static partial class HistoryEndpoints
{
    /// <summary>History exports streamed at once.</summary>
    public const int MaximumExports = 2;

    private static void MapExport(RouteGroupBuilder history)
    {
        var permits = new SemaphoreSlim(MaximumExports, MaximumExports);
        history.MapPost("/export", (HttpContext context, ExportRequest request) => ExportAsync(context, request, permits))
            .Produces<Stream>(200, "text/csv", "application/zip")
            .ProducesProblem(400).ProducesProblem(415).ProducesProblem(429).ProducesProblem(503)
            .WithDescription("""
                Raw signals over UTC [from,to). CSV accepts scalar streams only. ZIP includes full parent payloads
                (possibly unselected fields) and original schemas. Discard partial transfers on transport error
                and ZIPs without a final complete manifest. Two concurrent exports per gateway.
                CSV checks one matching row per stream before output. Reads use 256-row pages.
                ZIP supports up to 10000 distinct stream and revision pairs. Narrow the selection if exceeded.
                """);
    }

    private static async Task<IResult> ExportAsync(HttpContext context, ExportRequest request, SemaphoreSlim permits)
    {
        if (!Utc(request.From, out var from) || !Utc(request.To, out var to) || from >= to)
        {
            return InvalidInterval(context);
        }
        if (request.Streams is not { Count: > 0 and <= 10000 } || request.Streams.Any(k => k is null))
        {
            return Field(context, "streams", "Specify between 1 and 10000 explicit streams.");
        }
        var query = new RawQuery<StreamKey>([.. request.Streams.Select(k => new StreamKey(k.ProviderId, k.EntityId, k.SignalId))],
            from, to, (HistoryClock)request.TimeBasis, QualityPolicy: request.QualityPolicy,
            Required: request.RequiredFlags, Excluded: request.ExcludedFlags, Limit: HistoryExport.PageSize);
        try
        {
            query.Validate();
        }
        catch (ArgumentException)
        {
            return ApiProblems.Validation(context, "Specify distinct valid stream keys and compatible flag filters.");
        }

        var store = Store(context);
        var token = context.RequestAborted;
        if (!await permits.WaitAsync(0, token).ConfigureAwait(false))
        {
            context.Response.Headers.RetryAfter = "1";
            return ApiProblems.Create(context, 429, HistoryErrors.ExportLimit, "Both history exports are busy.",
                "Retry after one second or cancel another export.");
        }
        try
        {
            var generation = await store.GetRetentionGenerationAsync(token).ConfigureAwait(false);
            var metadata = await MetadataAsync(context, new(from, to), token).ConfigureAwait(false);
            var position = metadata.CommittedPosition;
            var export = new HistoryExport(store, query with { Boundary = new(position.Lineage, position.Token) }, generation);
            var csv = request.Format == ExportFormat.Csv;
            if (csv)
            {
                var live = context.RequestServices.GetRequiredService<GatewayRuntime>().Data?.Catalog;
                foreach (var key in query.Streams)
                {
                    if ((live != null && live.TryGetSignal(key.ProviderId, key.Id, out var plan)
                        && plan.Descriptor.ValueType is LogicalValueType.Array or LogicalValueType.Object)
                        || !await export.IsScalarAsync(key, token).ConfigureAwait(false))
                    {
                        return Field(context, "streams", "Choose ZIP for structured signals.");
                    }
                }
            }
            await export.PrepareAsync(token).ConfigureAwait(false);
            var response = context.Response;
            response.ContentType = csv ? "text/csv; charset=utf-8" : "application/zip";
            response.Headers.ContentDisposition = csv ? "attachment; filename=history.csv" : "attachment; filename=history.zip";
            response.Headers["X-History-Coverage"] = metadata.ReceiptCoverage.Status.ToString().ToLowerInvariant();
            await response.StartAsync(token).ConfigureAwait(false);
            if (csv)
            {
                await export.WriteCsvAsync(response.Body, token).ConfigureAwait(false);
            }
            else
            {
                await using var output = new HistoryExportStream(response.BodyWriter, token);
                await export.WriteZipAsync(output, request, metadata, token).ConfigureAwait(false);
                await output.FlushAsync(token).ConfigureAwait(false);
            }
            return Results.Empty;
        }
        finally
        {
            permits.Release();
        }
    }
}
