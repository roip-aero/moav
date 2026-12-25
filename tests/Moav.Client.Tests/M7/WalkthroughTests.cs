using System.Collections.Concurrent;
using System.Globalization;
using System.Text.Json;
using Moav.Contracts.Catalog;
using Moav.Contracts.History;
using Moav.Contracts.Identity;
using Moav.Contracts.Observations;
using Moav.Contracts.Quality;
using Moav.Contracts.Requests;
using Moav.Contracts.Subscriptions;
using Moav.Contracts.System;

namespace Moav.Client.Tests.M7;

/// <summary>
/// The walkthrough hosts several real gateways for half a minute. It runs on its own so that its load cannot push the
/// assembly's short-deadline tests past their limits.
/// </summary>
[CollectionDefinition(nameof(WalkthroughIsolation), DisableParallelization = true)]
public sealed class WalkthroughIsolation;

/// <summary>
/// simulation.md#three-source-acceptance-walkthrough through the C# SDK against the real combined gateway with history, then
/// a restart in each standalone configuration. Origins, entities, streams and operations all come from discovery.
/// </summary>
[Collection(nameof(WalkthroughIsolation))]
public sealed class WalkthroughTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    /// <summary>Longer than the five-second stale-after of the comparable signals.</summary>
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(30);

    /// <summary>One discovered source and the streams the walkthrough reads from it.</summary>
    private sealed record Origin(string Id, StreamKey Signal, ReportKey Report);

    [Fact]
    public async Task Three_sources_stay_isolated_and_history_survives_standalone_restarts()
    {
        var directory = Directory.CreateTempSubdirectory("moav-m7-");
        try
        {
            var recorded = await CombinedAsync(directory.FullName);
            foreach (var (type, providerId) in new[]
            {
                ("SyntheticUavA", recorded.Origins[0].Id),
                ("SyntheticUavB", recorded.Origins[1].Id),
                ("GroundStation", recorded.Origins[2].Id),
            })
            {
                await StandaloneAsync(type, providerId, directory.FullName, recorded);
            }
        }
        finally
        {
            try
            {
                directory.Delete(recursive: true);
            }
            catch (IOException)
            {
                // A stopped host can hold a file a moment longer; a leftover temporary directory fails no test.
            }
        }
    }

    private sealed record Recorded(
        IReadOnlyList<Origin> Origins, string CatalogRevision, string AdapterInstanceId, DateTimeOffset From, DateTimeOffset To,
        IReadOnlyDictionary<string, SignalObservation> First);

    /// <summary>Everything discovery offers about the sources, by the same code for every configuration.</summary>
    private static async Task<(CatalogManifest Catalog, IReadOnlyList<Origin> Origins, IReadOnlyList<OperationDescriptor> Operations)>
        DiscoverAsync(ICommunicationClient client)
    {
        var catalog = await client.GetCatalogAsync(cancellationToken: Ct);
        var origins = catalog.Sources.Select(source =>
        {
            var signal = Assert.Single(catalog.Signals, s =>
                s.ProviderId == source.ProviderId && s.Unit == "count" && s.Tags.Contains("comparable"));
            var report = Assert.Single(catalog.Reports, r => r.ProviderId == source.ProviderId && r.Id == signal.ReportId);
            var entity = Assert.Single(catalog.Entities, e => e.ProviderId == source.ProviderId);
            return new Origin(
                source.ProviderId, new(source.ProviderId, entity.Id, signal.Id), new(source.ProviderId, entity.Id, report.Id));
        }).ToArray();
        var operations = (await client.GetOperationsAsync(limit: 100, cancellationToken: Ct)).Items;
        return (catalog, origins, operations);
    }

    private static async Task<Recorded> CombinedAsync(string directory)
    {
        await using var gateway = await WalkthroughGateway.StartAsync("Demo", directory);
        await using var client = await gateway.ConnectAsync();
        await using var other = await gateway.ConnectAsync();
        var started = DateTimeOffset.UtcNow.AddSeconds(-5);

        var (catalog, origins, operations) = await DiscoverAsync(client);
        Assert.Equal(3, origins.Select(o => o.Id).Distinct().Count());
        var (a, b, station) = (origins[0], origins[1], origins[2]);
        var info = await client.GetSystemInfoAsync(Ct);

        var seen = new ConcurrentQueue<SystemHealth>();
        var seenByOther = new ConcurrentQueue<SystemHealth>();
        await using var health = await client.SubscribeHealthAsync((value, _) => Collect(seen, value), Ct);
        await using var otherHealth = await other.SubscribeHealthAsync((value, _) => Collect(seenByOther, value), Ct);

        // One client: three comparable signals, then a report.
        await using var signals = new Reader<SignalObservation>();
        await using var subscription = await client.SubscribeSignalsAsync(
            [.. origins.Select(o => o.Signal)],
            new SignalSubscriptionOptions { Delivery = DeliveryMode.EveryObservation }, Ct);
        signals.Start(subscription.ReadAllAsync, batch => batch.Observations);
        await using var reports = new Reader<ReportObservation>();
        await using var reportSubscription = await client.SubscribeReportsAsync(new SubscribeReportsRequest("m7-report", [b.Report]), Ct);
        reports.Start(reportSubscription.ReadAllAsync, batch => batch.Observations);
        await Eventually.TrueAsync(
            () => origins.All(o => signals.Items.Count(s => s.ProviderId == o.Id) >= 2) && !reports.Items.IsEmpty,
            "live values from all three sources and the report",
            Patience);

        // Each parent reference resolves to the report of its own source.
        var first = new Dictionary<string, SignalObservation>(StringComparer.Ordinal);
        foreach (var origin in origins)
        {
            var observation = signals.Items.First(s => s.ProviderId == origin.Id);
            first[origin.Id] = observation;
            var parent = await ParentAsync(client, observation.ObservationRef);
            Assert.Equal((origin.Id, origin.Report.ReportId, origin.Signal.EntityId),
                (parent.Item.Report.ProviderId, parent.Item.Report.ReportId, parent.Item.Report.EntityId));
            Assert.Equal(observation.Value!.Value.GetRawText(),
                Assert.Single(parent.Item.Signals, s => s.SignalId == origin.Signal.Id).Value!.Value.GetRawText());
        }

        var reported = reports.Items.First();
        Assert.Equal(b.Id, reported.ProviderId);
        Assert.Equal(b.Id, (await ParentAsync(client, reported.ObservationRef)).Item.Report.ProviderId);

        // Interrupt B through its discovered scenario operation.
        var interruptedRequest = await ScenarioAsync(client, operations, b.Id, "interrupted");
        await Eventually.TrueAsync(
            () => new[] { seen, seenByOther }.All(q => q.Any(h => Source(h, b.Id).Connectivity == "reconnecting")),
            "both clients to see B reconnecting",
            Patience);
        var interruptedAt = DateTimeOffset.UtcNow;
        var aCount = signals.Items.Count(s => s.ProviderId == a.Id);
        var stationCount = signals.Items.Count(s => s.ProviderId == station.Id);
        await Eventually.TrueAsync(
            async () => (await CurrentAsync(client, b.Signal)).Freshness == Freshness.Stale, "B to become stale", Patience);
        var stale = await CurrentAsync(client, b.Signal);
        foreach (var origin in new[] { a, station })
        {
            Assert.Equal(Freshness.Fresh, (await CurrentAsync(client, origin.Signal)).Freshness);
            Assert.Equal(("connected", "active"),
                (Source(seen.Last(), origin.Id).Connectivity, Source(seen.Last(), origin.Id).Activity));
        }

        Assert.True(signals.Items.Count(s => s.ProviderId == a.Id) > aCount + 10);
        Assert.True(signals.Items.Count(s => s.ProviderId == station.Id) > stationCount + 10);
        Assert.Equal(stale.Latest!.ObservationRef, signals.Items.Last(s => s.ProviderId == b.Id).ObservationRef);

        // Recover: B delivers again.
        var recoveredAt = DateTimeOffset.UtcNow;
        await ScenarioAsync(client, operations, b.Id, "normal");
        var bCount = signals.Items.Count(s => s.ProviderId == b.Id);
        await Eventually.TrueAsync(
            () => signals.Items.Count(s => s.ProviderId == b.Id) >= bCount + 3, "B to deliver again", Patience);
        Assert.Equal(Freshness.Fresh, (await CurrentAsync(client, b.Signal)).Freshness);

        // Pause B so current state, history and a new snapshot can be compared. Both clients see the pause.
        var pauseRequest = await ControlAsync(client, operations, b.Id, "simulation.pause", new { });
        await Eventually.TrueAsync(
            () => new[] { seen, seenByOther }.All(q => q.Any(h => Source(h, b.Id).Activity == "paused")),
            "both clients to see B paused",
            Patience);
        CurrentSignalState current = null!;
        await Eventually.TrueAsync(
            async () =>
            {
                current = await CurrentAsync(client, b.Signal);
                return signals.Items.Last(s => s.ProviderId == b.Id).ObservationRef == current.Latest!.ObservationRef;
            },
            "live delivery to reach current state",
            Patience);
        IReadOnlyList<RawItem<SignalObservation>> history = [];
        await Eventually.TrueAsync(
            async () =>
            {
                history = await HistoryAsync(client, b.Signal, started, DateTimeOffset.UtcNow.AddSeconds(5));
                return history.Any(i => i.Observation.ObservationRef == current.Latest!.ObservationRef);
            },
            "history to reach current state",
            Patience);
        Assert.Equal(current.Latest!.ObservationRef, history[^1].Observation.ObservationRef);
        await using (var again = await other.SubscribeSignalsAsync([b.Signal], new SignalSubscriptionOptions(), Ct))
        {
            Assert.Equal(current.Latest.ObservationRef, Assert.Single(again.Snapshot!.States).Latest!.ObservationRef);
        }

        // No current update was delivered twice, none went backwards and each one is recorded once.
        var live = signals.Items.Where(s => s.ProviderId == b.Id).ToArray();
        Assert.Equal(live.Length, live.Select(s => s.ObservationRef).Distinct().Count());
        Assert.Equal(live.Select(s => s.IngestionSequence).Order(), live.Select(s => s.IngestionSequence));
        var recordedRefs = history.Select(i => i.Observation.ObservationRef).ToArray();
        Assert.Equal(recordedRefs.Length, recordedRefs.Distinct().Count());
        Assert.Subset(recordedRefs.ToHashSet(), live.Select(s => s.ObservationRef).ToHashSet());
        Assert.Null(subscription.LastDeliveryGap);

        // The interruption is a visible hole in B's history only, and in B's own occurrence numbering.
        var quietFrom = interruptedAt.AddSeconds(1);
        Assert.True(recoveredAt - quietFrom > TimeSpan.FromSeconds(3));
        Assert.Empty(await HistoryAsync(client, b.Signal, quietFrom, recoveredAt));
        Assert.NotEmpty(await HistoryAsync(client, a.Signal, quietFrom, recoveredAt));
        Assert.NotEmpty(await HistoryAsync(client, station.Signal, quietFrom, recoveredAt));
        var numbers = (await ReportHistoryAsync(client, b.Report, started, DateTimeOffset.UtcNow.AddSeconds(5)))
            .Select(i => long.Parse(i.Observation.ObservationId!.Split('-')[^1], CultureInfo.InvariantCulture)).ToArray();
        Assert.Contains(numbers.Zip(numbers.Skip(1)), pair => pair.Second - pair.First > 10);
        await ControlAsync(client, operations, b.Id, "simulation.resume", new { });

        // A station scenario change reaches the station and neither UAV.
        var mark = DateTimeOffset.UtcNow;
        var uavHealth = new[] { a, b }.Select(o => Source(seen.Last(), o.Id)).ToArray();
        var stationRequest = await ScenarioAsync(client, operations, station.Id, "out-of-range");
        await Eventually.TrueAsync(
            () => signals.Items.Count(s => s.ProviderId == station.Id && s.Value!.Value.GetRawText() == "9999") >= 5,
            "the station scenario to reach its values",
            Patience);
        var until = DateTimeOffset.UtcNow;
        foreach (var origin in new[] { a, b })
        {
            var items = await ReportHistoryAsync(client, origin.Report, mark, until);
            Assert.True(items.Count >= 3);
            Assert.All(items, i => Assert.Equal(ObservationFlags.None, i.Observation.Flags));
            Assert.Single(items.Select(i => i.Observation.SourceSessionId).Distinct());
            Assert.All(signals.Items.Where(s => s.ProviderId == origin.Id),
                s => Assert.Equal(ObservationFlags.None, s.Flags));
        }

        var uavNow = (await client.GetSystemHealthAsync(Ct)).Sources;
        Assert.Equal(
            uavHealth.Select(h => (h.ProviderId, h.Connectivity)),
            uavNow.Where(s => s.ProviderId != station.Id).Select(s => (s.ProviderId, s.Connectivity)));
        await ScenarioAsync(client, operations, station.Id, "normal");

        // The changes are in the request history of the second client, with their owning source.
        var requests = (await other.GetRequestsAsync(limit: 100, cancellationToken: Ct)).Items;
        foreach (var (request, providerId) in new[]
        {
            (interruptedRequest, b.Id), (pauseRequest, b.Id), (stationRequest, station.Id),
        })
        {
            var summary = Assert.Single(requests, r => r.RequestId == request);
            Assert.Equal((providerId, RequestStatus.Succeeded), (summary.ProviderId, summary.Status));
        }

        // Ends before any standalone gateway records into the same database.
        return new(origins, catalog.Revision, info.AdapterInstanceId!, started, DateTimeOffset.UtcNow, first);
    }

    private static async Task StandaloneAsync(string type, string providerId, string directory, Recorded recorded)
    {
        await using var gateway = await WalkthroughGateway.StartAsync(type, directory);
        await using var client = await gateway.ConnectAsync();

        var (catalog, origins, operations) = await DiscoverAsync(client);
        var origin = Assert.Single(origins);
        Assert.Equal(recorded.Origins.Single(o => o.Id == providerId), origin);
        var info = await client.GetSystemInfoAsync(Ct);
        Assert.NotEqual(recorded.AdapterInstanceId, info.AdapterInstanceId);
        Assert.NotEqual(recorded.CatalogRevision, catalog.Revision);
        Assert.NotEmpty(operations);
        Assert.All(operations, o => Assert.Equal(providerId, o.ProviderId));

        await using var subscription = await client.SubscribeSignalsAsync(
            [origin.Signal], new SignalSubscriptionOptions { IncludeSnapshot = false }, Ct);
        await using var batches = subscription.ReadAllAsync(Ct).GetAsyncEnumerator(Ct);
        Assert.True(await batches.MoveNextAsync().AsTask().WaitAsync(Patience, Ct));
        Assert.All(batches.Current.Observations, o => Assert.Equal(catalog.Revision, o.CatalogRevision));

        // The combined run's records keep their origin and revision.
        var old = recorded.First[providerId];
        var items = await HistoryAsync(client, origin.Signal, recorded.From, recorded.To);
        var kept = Assert.Single(items, i => i.Observation.ObservationRef == old.ObservationRef).Observation;
        Assert.Equal((old.ProviderId, old.CatalogRevision), (kept.ProviderId, kept.CatalogRevision));
        Assert.All(items, i => Assert.Equal((providerId, recorded.CatalogRevision), (i.Observation.ProviderId, i.Observation.CatalogRevision)));
        var parent = await client.GetHistoryParentAsync(old.ObservationRef, Ct);
        Assert.Equal((providerId, recorded.CatalogRevision),
            (parent.Item.Report.ProviderId, parent.Item.Report.CatalogRevision));
    }

    private static Task Collect(ConcurrentQueue<SystemHealth> into, SystemHealth value)
    {
        into.Enqueue(value);
        return Task.CompletedTask;
    }

    private static OriginHealth Source(SystemHealth health, string providerId) =>
        health.Sources.Single(s => s.ProviderId == providerId);

    private static async Task<CurrentSignalState> CurrentAsync(ICommunicationClient client, StreamKey stream) =>
        Assert.Single((await client.QueryCurrentSignalsAsync([stream], Ct)).Items);

    private static async Task<string> ControlAsync(
        ICommunicationClient client, IReadOnlyList<OperationDescriptor> operations, string providerId, string capability,
        object input)
    {
        var operation = Assert.Single(operations, o => o.ProviderId == providerId && o.Capabilities.Contains(capability));
        var result = await client.ExecuteAsync(
            new SubmitRequest(providerId, operation.Id, operation.Version, Guid.NewGuid().ToString("N"),
                JsonSerializer.SerializeToElement(input)),
            Ct);
        Assert.Equal(RequestStatus.Succeeded, result.Status);
        return result.RequestId;
    }

    private static Task<string> ScenarioAsync(
        ICommunicationClient client, IReadOnlyList<OperationDescriptor> operations, string providerId, string scenario) =>
        ControlAsync(client, operations, providerId, "simulation.scenario", new { scenario });

    private static async Task<HistoryParent> ParentAsync(ICommunicationClient client, string observationRef)
    {
        HistoryParent? parent = null;
        await Eventually.TrueAsync(
            async () =>
            {
                try
                {
                    parent = await client.GetHistoryParentAsync(observationRef, Ct);
                    return true;
                }
                catch (MoavApiException error)
                    when (error.Status == System.Net.HttpStatusCode.NotFound
                        || (error.Status == System.Net.HttpStatusCode.Conflict && error.Code == "PARENT_PENDING"))
                {
                    // Live publication may precede persistence, and the gateway answers PARENT_PENDING until recording
                    // catches up.
                    return false;
                }
            },
            "the parent report to be recorded");
        return parent!;
    }

    private static async Task<IReadOnlyList<RawItem<SignalObservation>>> HistoryAsync(
        ICommunicationClient client, StreamKey stream, DateTimeOffset from, DateTimeOffset to)
    {
        var page = await client.QuerySignalHistoryAsync(
            new([new(stream.ProviderId, stream.EntityId, stream.Id)], Utc(from), Utc(to), TimeBasis.Received), Ct);
        Assert.False(page.HasMore);
        return Assert.Single(page.Items).Items;
    }

    private static async Task<IReadOnlyList<RawItem<ReportObservation>>> ReportHistoryAsync(
        ICommunicationClient client, ReportKey report, DateTimeOffset from, DateTimeOffset to)
    {
        var page = await client.QueryReportHistoryAsync(new([report], Utc(from), Utc(to), TimeBasis.Received), Ct);
        Assert.False(page.HasMore);
        return Assert.Single(page.Items).Items;
    }

    private static string Utc(DateTimeOffset time) => time.UtcDateTime.ToString("O", CultureInfo.InvariantCulture);

    /// <summary>Reads one subscription into a queue until disposed.</summary>
    private sealed class Reader<T> : IAsyncDisposable
    {
        private readonly CancellationTokenSource stop = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        private Task reading = Task.CompletedTask;

        public ConcurrentQueue<T> Items { get; } = new();

        public void Start<TBatch>(
            Func<CancellationToken, IAsyncEnumerable<TBatch>> read, Func<TBatch, IReadOnlyList<T>> observations) =>
            reading = Task.Run(async () =>
            {
                try
                {
                    await foreach (var batch in read(stop.Token))
                    {
                        foreach (var item in observations(batch))
                        {
                            Items.Enqueue(item);
                        }
                    }
                }
                catch (OperationCanceledException) when (stop.IsCancellationRequested)
                {
                }
            });

        public async ValueTask DisposeAsync()
        {
            await stop.CancelAsync();
            await reading;
            stop.Dispose();
        }
    }
}
