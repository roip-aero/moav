using Moav.Application.History.Models;
using Moav.Contracts.Identity;
using Moav.Contracts.Observations;
using Moav.Contracts.Quality;
using Moav.Contracts.Subscriptions;

namespace Moav.Application.Tests.History.InMemory;

internal sealed partial class MemoryHistory
{
    private sealed record Candidate<TKey, T>(TKey Key, string Id, T Observation, DateTimeOffset? Source,
        DateTimeOffset Received, ObservationFlags Flags, Validity Validity, Availability Availability);

    public Task<RawPage<StreamKey, SignalObservation>> QuerySignalsAsync(RawQuery<StreamKey> query, CancellationToken cancellationToken) =>
        Read<StreamKey, SignalObservation>(query, item => item.Signals.Select(s =>
            new Candidate<StreamKey, SignalObservation>(new(s.ProviderId, s.EntityId, s.SignalId), s.SignalId, s,
                s.SourceTimestamp, s.ReceivedTimestamp, s.Flags, s.Validity, s.Availability)), cancellationToken);

    public Task<RawPage<ReportStreamKey, ReportObservation>> QueryReportsAsync(RawQuery<ReportStreamKey> query, CancellationToken cancellationToken) =>
        Read<ReportStreamKey, ReportObservation>(query, item =>
        {
            var r = item.Report;
            return [new(new(r.ProviderId, r.EntityId, r.ReportId), r.ReportId, r, r.SourceTimestamp,
                r.ReceivedTimestamp, r.Flags, r.Validity, Availability.Present)];
        }, cancellationToken);

    private Task<RawPage<TKey, T>> Read<TKey, T>(RawQuery<TKey> query,
        Func<AcceptedOccurrence, IEnumerable<Candidate<TKey, T>>> select, CancellationToken cancellationToken) where TKey : notnull
    {
        cancellationToken.ThrowIfCancellationRequested();
        query.Validate();
        lock (gate)
        {
            var boundary = query.Boundary ?? Position(high);
            var status = Resolve(boundary, out var end);
            if (status != PositionStatus.Available)
            {
                return Task.FromResult(new RawPage<TKey, T>(status, boundary, [], false, 0));
            }
            var requested = query.Streams.ToHashSet();
            var matches = new List<(TKey Key, string Id, long Order, HistoryItem<T> Item)>();
            var missing = 0;
            foreach (var (order, occurrence) in rows.TakeWhile(pair => pair.Key <= end))
            {
                cancellationToken.ThrowIfCancellationRequested();
                foreach (var c in select(occurrence))
                {
                    if (!requested.Contains(c.Key) || (c.Flags & query.Required) != query.Required || (c.Flags & query.Excluded) != 0 ||
                        (query.QualityPolicy != QualityPolicy.AllObservations && c.Flags.HasFlag(ObservationFlags.Duplicate)) ||
                        (query.QualityPolicy == QualityPolicy.ValidMeasurements &&
                            (c.Flags.HasFlag(ObservationFlags.OutOfOrder) || c.Validity != Validity.Valid || c.Availability != Availability.Present)))
                    {
                        continue;
                    }
                    if (query.TimeBasis == HistoryClock.Source && c.Source == null)
                    {
                        if (c.Received >= query.From && c.Received < query.To)
                        {
                            missing++;
                        }
                        continue;
                    }
                    var time = query.TimeBasis == HistoryClock.Received ? c.Received : c.Source ?? c.Received;
                    if (time < query.To && (query.IncludePrevious || time >= query.From))
                    {
                        matches.Add((c.Key, c.Id, order, new(c.Observation, Position(order), time,
                            query.TimeBasis == HistoryClock.Effective && c.Source == null)));
                    }
                }
            }

            var sorted = matches.OrderBy(x => x.Item.Timestamp).ThenBy(x => x.Order).ThenBy(x => x.Id, StringComparer.Ordinal).ToArray();
            var previous = sorted.TakeWhile(x => x.Item.Timestamp < query.From).Reverse().DistinctBy(x => x.Key).Reverse();
            var page = previous.Concat(sorted.Where(x => x.Item.Timestamp >= query.From))
                .Where(x => query.After == null || query.After.Precedes(x.Item.Timestamp.UtcTicks, x.Order, x.Id))
                .Take(query.Limit + 1).ToArray();
            var lookup = page.Take(query.Limit).ToLookup(x => x.Key, x => x.Item);
            var series = query.Streams.Select(key => new HistorySeries<TKey, T>(key,
                [.. lookup[key].Where(i => i.Timestamp >= query.From)], lookup[key].FirstOrDefault(i => i.Timestamp < query.From)));
            var last = page.Take(query.Limit).LastOrDefault();
            HistoryKey? next = page.Length > query.Limit ? new(last.Item.Timestamp.UtcTicks, last.Order, last.Id) : null;
            return Task.FromResult(new RawPage<TKey, T>(status, boundary, [.. series], next != null, missing, next)
            {
                MatchingRows = query.CountMatches ? matches.Count : null
            });
        }
    }
}
