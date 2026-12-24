using System.Collections.Immutable;
using Moav.Application.History.Models;
using Moav.Infrastructure.Sqlite;

namespace Moav.Application.Tests.History.Feasibility;

public sealed class CatalogCacheTests : IDisposable
{
    private readonly DirectoryInfo directory = Directory.CreateTempSubdirectory();

    public void Dispose() => directory.Delete(true);

    [Fact]
    public async Task Page_limit_breaks_receipt_ties_by_position_then_signal_and_preserves_request_order()
    {
        var token = TestContext.Current.CancellationToken;
        var fixture = new TestFixture();
        using var store = new SqliteHistoryStore(Path.Combine(directory.FullName, "ties.db"));
        await store.SaveCatalogAsync(fixture.Catalog.Manifest, token);
        var first = fixture.Processor.Process(TestFixture.Make("unit-a", 1, TestFixture.Start));
        var second = fixture.Processor.Process(TestFixture.Make("unit-a", 2, TestFixture.Start));
        await store.WriteBatchAsync([new(first.Report!, first.Signals), new(second.Report!, second.Signals)], token);
        var keys = first.Signals.OrderByDescending(s => s.SignalId, StringComparer.Ordinal)
            .Select(s => new Moav.Contracts.Identity.StreamKey(s.ProviderId, s.EntityId, s.SignalId)).ToImmutableArray();
        var page = await store.QuerySignalsAsync(new(keys, TestFixture.Start, TestFixture.Start.AddSeconds(1),
            HistoryClock.Received, Limit: 5), token);
        Assert.True(page.Truncated);
        Assert.Equal(keys, page.Series.Select(s => s.Stream));
        Assert.Equal([1, 1, 1, 2], page.Series.Select(s => s.Items.Length));
        Assert.Equal([1L, 2L], page.Series[^1].Items.Select(i => i.Observation.IngestionSequence));
    }

    [Fact]
    public async Task Replacing_an_expired_revision_cannot_reuse_cached_signal_definitions()
    {
        var token = TestContext.Current.CancellationToken;
        var fixture = new TestFixture();
        var catalog = fixture.Catalog.Manifest;
        using var store = new SqliteHistoryStore(Path.Combine(directory.FullName, "revision.db"));
        await store.SaveCatalogAsync(catalog, token);

        AcceptedOccurrence Sample(int level)
        {
            var result = fixture.Processor.Process(TestFixture.Make("unit-a", level, TestFixture.Start));
            return new(result.Report!, result.Signals);
        }

        await store.WriteBatchAsync([Sample(1)], token);
        await store.SaveCatalogAsync(catalog with { Revision = "next" }, token);
        await store.ApplyRetentionAsync(new(TestFixture.Start.AddSeconds(1)), token);
        Assert.Null(await store.GetCatalogAsync(catalog.Revision, token));

        var boundary = await store.GetPositionAsync(token);
        var replacement = catalog with { Signals = [.. catalog.Signals.Skip(1)] };
        await store.SaveCatalogAsync(replacement, token);
        var stale = Sample(2);
        await Assert.ThrowsAsync<ArgumentException>(() => store.WriteBatchAsync([stale], token));
        Assert.Equal(boundary, await store.GetPositionAsync(token));
        var valid = new AcceptedOccurrence(stale.Report, stale.Signals.Where(s => s.SignalId != catalog.Signals[0].Id));
        var end = await store.WriteBatchAsync([valid], token);
        var retained = await store.RecoverAsync(new(boundary, end), token);
        Assert.Equal(valid.Report.ObservationRef, Assert.Single(retained.Items).Occurrence.Report.ObservationRef);
    }
}
