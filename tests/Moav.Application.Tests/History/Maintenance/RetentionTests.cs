using System.Text.Json;
using Microsoft.Extensions.Time.Testing;
using Moav.Application.History.Contracts;
using Moav.Application.History.Maintenance;
using Moav.Application.History.Models;
using Moav.Contracts.Catalog;
using Moav.Contracts.Observations;
using Moav.Contracts.Quality;
using Moav.Infrastructure.Sqlite;

namespace Moav.Application.Tests.History.Maintenance;

public sealed class RetentionTests : IDisposable
{
    private readonly DirectoryInfo directory = Directory.CreateTempSubdirectory();
    private string PathName => Path.Combine(directory.FullName, "history.db");
    private static CancellationToken Token => TestContext.Current.CancellationToken;
    private static readonly DateTimeOffset Cut = DateTimeOffset.UnixEpoch;
    private readonly FakeTimeProvider clock = new(Cut.AddHours(1));
    public void Dispose() => directory.Delete(true);

    private static CatalogManifest Catalog(string revision) => new("1.0", revision, "lab.adapter", [new("lab", "Lab", revision, [])], [],
        [new("lab", "packet", "Packet", "schema", 1, false, null, [], [])],
        [new("lab", "n", "packet", "/n", LogicalValueType.UInt64, "Number", null, null, null, null, null, null, [], [])],
        [new("schema", 1, JsonElement.Parse("""{"type":"object"}"""))]);

    private static AcceptedOccurrence Row(int id, int ticks, string revision = "current")
    {
        var received = Cut.AddTicks(ticks);
        var source = Cut.AddDays(-ticks);
        var report = new ReportObservation("lab", null, "packet", revision, 1, null, null, "session", id, $"item-{id}", source, received,
            JsonElement.Parse("""{"n":"1"}"""), Validity.Valid, ObservationFlags.None);
        return new(report, [new SignalObservation("lab",null,"n","packet",report.ObservationRef,revision,"session",id,source,received,source,
            report.Data.GetProperty("n"),Availability.Present,report.Validity,report.Flags)]);
    }

    [Fact]
    public async Task Timer_checks_each_minute_and_cancels_while_idle()
    {
        using var source = CancellationTokenSource.CreateLinkedTokenSource(Token);
        var deleting = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var store = new SqliteHistoryStore(PathName) { OnRetaining = () => deleting.TrySetResult() };
        await store.SaveCatalogAsync(Catalog("current"), Token);
        await store.WriteBatchAsync([Row(1, 0)], Token);
        var running = new HistoryMaintenance(store, clock).RunAsync(source.Token);
        clock.Advance(TimeSpan.FromSeconds(59));
        Assert.False(deleting.Task.IsCompleted);
        clock.Advance(TimeSpan.FromSeconds(1));
        await deleting.Task.WaitAsync(TimeSpan.FromSeconds(5), Token);
        // Synchronize with the shared writer before cancelling the timer.
        await store.SaveCatalogAsync(Catalog("current"), Token);
        source.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => running);
        Assert.Equal(ParentStatus.Expired, (await store.LookupParentAsync("item-1", Token)).Status);
    }

    [Fact]
    public async Task Pressure_is_rechecked_after_each_batch_and_expires_recovery_checkpoint()
    {
        using var store = new SqliteHistoryStore(PathName);
        await store.SaveCatalogAsync(Catalog("current"), Token);
        var first = await store.WriteBatchAsync([Row(1, 1)], Token);
        var end = await store.WriteBatchAsync([Row(2, 2), Row(3, 3)], Token);
        var page = await store.RecoverAsync(new(null, end, 1), Token);
        Assert.True(page.HasMore);
        Assert.Equal(first, Assert.Single(page.Items).Position);
        int readings = 0;
        var result = await new HistoryMaintenance(store, clock, _ => ++readings == 1, 1).CheckAsync(Token);
        Assert.Equal(1, result.Removed);
        Assert.True(result.Accounting.DatabaseBytes > 0);
        Assert.Equal(Cut.AddTicks(2), result.Available!.From);
        Assert.Equal(PositionStatus.Expired, (await store.RecoverAsync(new(first, end), Token)).Status);
        IHistoryCoverage coverage = store;
        Assert.Equal("diskPressure", Assert.Single((await coverage.GetCoverageAsync(new(Cut, Cut.AddMinutes(1)), Token)).Gaps).Reason);
        var empty = await new HistoryMaintenance(store, clock, _ => true, 1).CheckAsync(Token);
        Assert.Null(empty.Available);
        Assert.Equal(2, empty.Removed);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Interrupted_deletion_rolls_back_children_gaps_and_checkpoint(bool cancel)
    {
        using var source = CancellationTokenSource.CreateLinkedTokenSource(Token);
        using var store = new SqliteHistoryStore(PathName)
        {
            OnRetaining = () =>
        {
            if (!cancel) { throw new IOException(); }
            source.Cancel();
        }
        };
        await store.SaveCatalogAsync(Catalog("current"), Token);
        var position = await store.WriteBatchAsync([Row(1, -1)], Token);
        IHistoryMaintenance maintenance = store;
        var task = maintenance.ApplyRetentionAsync(new(Cut), source.Token);
        if (cancel)
        {
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => task);
        }
        else
        {
            await Assert.ThrowsAsync<IOException>(() => task);
        }
        using var reopened = new SqliteHistoryStore(PathName);
        Assert.Equal(position, await reopened.GetPositionAsync(Token));
        Assert.Single(Assert.Single((await reopened.RecoverAsync(new(null, position), Token)).Items).Occurrence.Signals);
        Assert.Empty((await reopened.GetCoverageAsync(new(Cut.AddMinutes(-1), Cut), Token)).Gaps);
    }

    [Fact]
    public async Task Split_receipt_tie_keeps_the_survivor_and_accounts_for_a_pinned_wal()
    {
        using var store = new SqliteHistoryStore(PathName);
        await store.SaveCatalogAsync(Catalog("current"), Token);
        await store.WriteBatchAsync([Row(1, -1), Row(2, -1)], Token);
        using var reader = store.OpenReader();
        using var snapshot = reader.BeginTransaction(deferred: true);
        _ = SqliteHistoryStore.Boundary(snapshot);
        IHistoryMaintenance maintenance = store;
        var result = await maintenance.ApplyRetentionAsync(new(Cut, 1), Token);
        Assert.True(result.HasMore);
        Assert.Equal(Cut.AddTicks(-1), result.Available!.From);
        Assert.Equal(ParentStatus.Expired, (await store.LookupParentAsync("item-1", Token)).Status);
        Assert.Single((await store.LookupParentAsync("item-2", Token)).Item!.Occurrence.Signals);
        Assert.True(result.Accounting.WalBytes > 0);
        Assert.Equal(new FileInfo(PathName + "-wal").Length, result.Accounting.WalBytes);
        Assert.Equal(new FileInfo(PathName).Length, result.Accounting.DatabaseBytes);
        Assert.True(result.Accounting.ReusableBytes >= 0);
    }

    [Fact]
    public async Task Rolling_window_uses_strict_receipt_cutoff_and_releases_superseded_schemas()
    {
        using var store = new SqliteHistoryStore(PathName);
        await store.SaveCatalogAsync(Catalog("old"), Token);
        await store.SaveCatalogAsync(Catalog("current"), Token);
        await store.WriteBatchAsync([Row(1, 0), Row(2, -1, "old"), Row(3, 1)], Token);
        var result = await new HistoryMaintenance(store, clock).CheckAsync(Token);
        Assert.Equal(1, result.Removed);
        Assert.Equal(new ReceiptInterval(Cut, Cut.AddTicks(2)), result.Available);
        Assert.Equal(ParentStatus.Expired, (await store.LookupParentAsync("item-2", Token)).Status);
        Assert.Null(await store.GetCatalogAsync("old", Token));
        Assert.Single((await store.GetCatalogAsync("current", Token))!.Schemas!);
    }
}
