using Moav.Application.History.Contracts;
using Moav.Application.History.Models;
using Moav.Application.History.Restoration;
using Moav.Contracts.Identity;
using Moav.Infrastructure.Sqlite;

namespace Moav.Application.Tests.History.Restoration;

public sealed class CurrentStateRestorationTests
{
    [Fact]
    public async Task RestorationCanPagePastRetentionHolesAfterReceiptClockRollback()
    {
        var token = TestContext.Current.CancellationToken;
        var directory = Directory.CreateTempSubdirectory();
        try
        {
            using var store = new SqliteHistoryStore(Path.Combine(directory.FullName, "clock.sqlite"));
            var fixture = new TestFixture();
            await store.SaveCatalogAsync(fixture.Catalog.Manifest, token);
            AcceptedOccurrence Sample(DateTimeOffset receipt)
            {
                var result = fixture.Processor.Process(TestFixture.Make("unit-a", 1, TestFixture.Start));
                return new(result.Report! with { ReceivedTimestamp = receipt },
                    result.Signals.Select(s => s with { ReceivedTimestamp = receipt }));
            }
            var retained = Sample(TestFixture.Start);
            var expired = Sample(TestFixture.Start.AddHours(-2));
            var last = Sample(TestFixture.Start);
            var end = await store.WriteBatchAsync([retained, expired, last], token);
            await ((IHistoryMaintenance)store).ApplyRetentionAsync(new(TestFixture.Start.AddHours(-1)), token);
            IHistoryRestoration reader = store;
            var first = await reader.ReadRestorationAsync(new(null, end, 1), token);
            var page = await reader.ReadRestorationAsync(new(first.Items.Single().Position, end, 1), token);
            var direct = await store.ReadRestorationAsync(new(first.Items.Single().Position, end, 1), token);
            Assert.Equal(last.Report.ObservationRef, Assert.Single(direct.Items).Occurrence.Report.ObservationRef);
            Assert.Equal(last.Report.ObservationRef, Assert.Single(page.Items).Occurrence.Report.ObservationRef);
        }
        finally
        {
            directory.Delete(true);
        }
    }

    [Fact]
    public async Task ChangedUnitAndRemovedEntityDoNotHideCompatibleEqualTimeWinner()
    {
        var token = TestContext.Current.CancellationToken;
        var directory = Directory.CreateTempSubdirectory();
        try
        {
            using var store = new SqliteHistoryStore(Path.Combine(directory.FullName, "history.sqlite"));
            var old = new TestFixture();
            await store.SaveCatalogAsync(old.Catalog.Manifest, token);
            AcceptedOccurrence Sample(string entity, string gateway, long sequence, int level)
            {
                var result = old.Processor.Process(TestFixture.Make(entity, level, TestFixture.Start, x: level));
                return new(result.Report! with { GatewaySessionId = gateway, IngestionSequence = sequence },
                    result.Signals.Select(s => s with { GatewaySessionId = gateway, IngestionSequence = sequence }));
            }
            var winner = Sample("unit-a", "second", 1, 24);
            var end = await store.WriteBatchAsync([Sample("unit-a", "first", 90, 10),
                Sample("unit-a2", "first", 91, 12), winner], token);

            var catalog = TestFixture.LoadCatalog();
            var active = new TestFixture(catalog: catalog with
            {
                Revision = "new-revision",
                Entities = [catalog.Entities.Single(e => e.Id == "unit-a")],
                Signals = [.. catalog.Signals.Select(s => s.Id == "a.level" ? s with { Unit = "changed" } : s)]
            });
            var live = await CurrentStateRestoration.RestoreAsync(store, active.Catalog, active.Time, active.Options, "third", token);
            var reading = new StreamKey(TestFixture.ProviderId, "unit-a", "a.reading-x");
            var changed = new StreamKey(TestFixture.ProviderId, "unit-a", "a.level");
            Assert.Null(live.QueryReport(TestFixture.ProviderId, "unit-a2", "a.overview"));
            Assert.Null(live.Query([changed]).Single().Latest);
            var snapshot = live.Subscribe("connection", new("history", [reading]));
            Assert.Equal(0, snapshot.BoundarySequence);
            Assert.Equal(0, snapshot.Subscription!.PendingCount);
            var latest = Assert.Single(snapshot.Snapshot).Latest!;
            Assert.Equal(24, latest.Value!.Value.GetDouble());
            Assert.Equal(winner.Report.ObservationRef, latest.ObservationRef);
            Assert.Equal(old.Catalog.Revision, latest.CatalogRevision);
            Assert.Equal("second", latest.RestoredFrom!.GatewaySessionId);
            Assert.Equal(1, latest.RestoredFrom.IngestionSequence);
            Assert.Equal("third", latest.GatewaySessionId);
            Assert.Equal(0, latest.IngestionSequence);
            Assert.Equal(end, await store.GetPositionAsync(token));
            var next = active.Processor.Process(TestFixture.Make("unit-a", 11, TestFixture.Start));
            live.Commit(next.Report!, next.Signals);
            Assert.Null(live.Query([reading]).Single().Latest!.RestoredFrom);
        }
        finally
        {
            directory.Delete(true);
        }
    }
}
