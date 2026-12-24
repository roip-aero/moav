using Moav.Application.History.Models;
using Moav.Application.History.Queries;
using Moav.Contracts.Catalog;
using Moav.Contracts.Errors;
using Moav.Contracts.History;
using Moav.Contracts.Identity;
using Moav.Contracts.Observations;
using Moav.Gateway.Runtime;

namespace Moav.Gateway.Api;

internal static partial class HistoryEndpoints
{
    private const string AggregateDescription = """
         For numericBuckets supply positive integer bucketWidthMs. UTC buckets start at from, end exclusively and clip at to.
        Each series returns buckets and empty items. All filtered rows contribute to total and overlapping quality counts.
        Valid present measurements excluding duplicates and out-of-order rows contribute to statistics. First ties win
        by selected time then durable order. Average is invariant decimal text rounded once, nearest even at the greater
        of 28 fractional places and maximum normalized input scale. For stateTransitions items contain the initial
        boolean or enum and subsequent value or availability changes, using previous as baseline if requested.
        Aggregates require no cursor and must fit limit across streams including previous. Narrow the interval if exceeded.
        """;

    private static IResult Field(HttpContext context, string name, string detail) =>
        ApiProblems.Validation(context, detail, errors: new Dictionary<string, string[]>(StringComparer.Ordinal) { [name] = [detail] });

    private static async Task<IResult> AggregateAsync(HttpContext context, HistoryQuery<SignalKey> request,
        RawQuery<StreamKey> raw, CancellationToken requestToken)
    {
        var store = Store(context);
        // A request deadline can replace RequestAborted after parameter binding.
        var aborted = context.RequestAborted;
        using var linked = aborted == requestToken ? null : CancellationTokenSource.CreateLinkedTokenSource(requestToken, aborted);
        var token = linked?.Token ?? aborted;
        token.ThrowIfCancellationRequested();
        var live = context.RequestServices.GetRequiredService<GatewayRuntime>().Data?.Catalog;
        var width = (long)(request.BucketWidthMs ?? 0) * TimeSpan.TicksPerMillisecond;
        var count = width == 0 ? 0 : 1 + ((raw.To - raw.From).Ticks - 1) / width;
        IResult TooMany() => Field(context, "limit", "Narrow the interval or increase the limit to fit all results.");
        if (count > raw.Limit / raw.Streams.Length)
        {
            return TooMany();
        }

        var generation = await store.GetRetentionGenerationAsync(token).ConfigureAwait(false);
        var metadata = await MetadataAsync(context, new(raw.From, raw.To), token).ConfigureAwait(false);
        var position = metadata.CommittedPosition;
        long? expected = null;
        for (int attempt = 0; attempt < 3; attempt++)
        {
            var query = raw with { Boundary = new(position.Lineage, position.Token), Limit = Math.Min(raw.Limit, 1024) };
            var series = request.Streams.Select(key => new SignalAggregate(key, raw.From, raw.To, width, (int)count)).ToArray();
            var remaining = raw.Limit - (int)count * series.Length;
            var missing = 0;
            var catalogs = new Dictionary<string, Dictionary<(string Provider, string Id), SignalDescriptor>>(StringComparer.Ordinal);
            IResult Incompatible(int i) => Field(context, $"streams[{i}]", "Select a compatible signal type for this mode across all revisions.");
            do
            {
                token.ThrowIfCancellationRequested();
                var page = await store.QuerySignalsAsync(query with { CountMatches = query.After is null }, token).ConfigureAwait(false);
                token.ThrowIfCancellationRequested();
                if (page.Status != PositionStatus.Available)
                {
                    return RetentionProblem(context);
                }

                if (query.After is null)
                {
                    if (expected is null && generation != await store.GetRetentionGenerationAsync(token).ConfigureAwait(false))
                    {
                        return RetentionProblem(context);
                    }
                    var matches = page.MatchingRows + page.MissingSourceCount;
                    expected ??= matches;
                    if (matches is null || expected != matches)
                    {
                        return RetentionProblem(context);
                    }
                }
                missing = page.MissingSourceCount;
                for (int i = 0; i < series.Length; i++)
                {
                    var part = page.Series[i];
                    var target = series[i];
                    foreach (var row in part.Items.Prepend(part.Previous))
                    {
                        if (row is null)
                        {
                            continue;
                        }

                        token.ThrowIfCancellationRequested();
                        var revision = row.Observation.CatalogRevision;
                        if (!catalogs.TryGetValue(revision, out var catalog))
                        {
                            if (catalogs.Count >= 8)
                            {
                                catalogs.Clear();
                            }

                            var manifest = await store.GetCatalogAsync(revision, token).ConfigureAwait(false)
                                ?? throw new InvalidDataException("Missing historical catalog.");
                            catalog = manifest.Signals.ToDictionary(s => (s.ProviderId, s.Id));
                            catalogs.Add(revision, catalog);
                        }
                        if (!catalog.TryGetValue((part.Stream.ProviderId, part.Stream.Id), out var descriptor)
                            || !target.Accepts(descriptor))
                        {
                            return Incompatible(i);
                        }

                        try
                        {
                            if (target.Add(row, descriptor, ReferenceEquals(row, part.Previous), token) && --remaining < 0)
                            {
                                return TooMany();
                            }
                        }
                        catch (OverflowException ex)
                        {
                            return Field(context, $"streams[{i}]", ex.Message);
                        }
                    }
                }
                query = query with { After = page.Next };
            } while (query.After != null);

            var current = await store.GetRetentionGenerationAsync(token).ConfigureAwait(false);
            if (generation != current)
            {
                generation = current;
                continue;
            }

            for (int i = 0; i < series.Length; i++)
            {
                var key = raw.Streams[i];
                if (!series[i].HasDescriptor && live != null && live.TryGetSignal(key.ProviderId, key.Id, out var plan)
                    && !series[i].Accepts(plan.Descriptor))
                {
                    return Incompatible(i);
                }
            }
            return Results.Ok(new HistoryResult<SignalKey, SignalObservation>(
                [.. series.Select(s => s.Finish(token))], metadata, false, missing));
        }
        return ApiProblems.Create(context, 503, HistoryErrors.Unavailable, "History changed during retention.", "Retry with a new query.");
    }
}
