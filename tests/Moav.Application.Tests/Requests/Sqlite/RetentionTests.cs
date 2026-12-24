using Microsoft.Extensions.Time.Testing;
using Moav.Application.Requests.Abstractions;
using Moav.Contracts.Requests;
using Moav.Infrastructure.Sqlite;
using Moav.Infrastructure.Sqlite.Requests;

namespace Moav.Application.Tests.Requests.Sqlite;

public sealed class RetentionTests : LedgerFixture
{
    private readonly FakeTimeProvider time = new(Start);

    [Fact]
    public async Task Terminal_data_is_kept_for_24_hours_by_default_then_purged_with_its_dependents()
    {
        var retention = new RequestRetention(Ledger, time);
        await MoveAsync(await AdmitAsync(Request("done")), RequestStatus.Cancelled, Start.AddHours(1));
        await Ledger.RecordLateEvidenceAsync(new LateEvidence("done", Start, "A", "late"), Token);

        time.Advance(TimeSpan.FromHours(25));
        Assert.Equal(0, await retention.PurgeExpiredAsync(100, Token));
        Assert.Equal(AdmissionDisposition.Replayed,
            (await Ledger.AdmitAsync(Request("again", key: "key-done"), 10, Token)).Disposition);

        time.Advance(TimeSpan.FromTicks(1));
        Assert.Equal(1, await retention.PurgeExpiredAsync(100, Token));

        Assert.Null(await Open().GetAsync("done", Token));
        Assert.Null(await Ledger.FindByKeyAsync("key-done", Token));
        Assert.Equal(0, Scalar("SELECT (SELECT COUNT(*) FROM events)+(SELECT COUNT(*) FROM late_evidence)"));
        Assert.Equal(AdmissionDisposition.Accepted,
            (await Ledger.AdmitAsync(Request("again", key: "key-done"), 10, Token)).Disposition);
    }

    [Fact]
    public async Task Unresolved_work_keeps_its_key_however_old_it_is()
    {
        await AdmitAsync(Request("accepted"));
        await MoveAsync(await AdmitAsync(Request("running")), RequestStatus.Running, Start);
        await MoveAsync(await MoveAsync(await AdmitAsync(Request("cancelling")), RequestStatus.Running, Start),
            RequestStatus.CancellationRequested, Start);

        time.Advance(TimeSpan.FromDays(365));

        Assert.Equal(0, await new RequestRetention(Ledger, time).PurgeExpiredAsync(100, Token));
        Assert.Equal(0, await Ledger.PurgeAsync(DateTimeOffset.MaxValue, 100, Token));
        Assert.Equal(3, Scalar("SELECT COUNT(*) FROM requests"));
    }

    [Fact]
    public async Task A_key_is_kept_for_24_hours_from_acceptance_even_if_the_clock_stepped_back()
    {
        await MoveAsync(await AdmitAsync(Request("done")), RequestStatus.Cancelled, Start.AddHours(-2));
        time.Advance(TimeSpan.FromHours(23));

        Assert.Equal(0, await new RequestRetention(Ledger, time).PurgeExpiredAsync(100, Token));
    }

    [Fact]
    public async Task Purge_is_bounded_oldest_first_and_longer_retention_is_honoured()
    {
        for (var i = 0; i < 3; i++)
        {
            await MoveAsync(await AdmitAsync(Request("r" + i)), RequestStatus.Cancelled, Start.AddMinutes(3 - i));
        }

        var retention = new RequestRetention(Ledger, time, TimeSpan.FromHours(48));
        time.Advance(TimeSpan.FromHours(47));
        Assert.Equal(0, await retention.PurgeExpiredAsync(100, Token));
        time.Advance(TimeSpan.FromHours(2));

        Assert.Equal(2, await retention.PurgeExpiredAsync(2, Token));
        Assert.NotNull(await Ledger.GetAsync("r0", Token));
        Assert.Equal(1, await retention.PurgeExpiredAsync(2, Token));
    }

    [Fact]
    public async Task Sequences_keep_increasing_after_purge()
    {
        var first = await AdmitAsync(Request("a"));
        await MoveAsync(first, RequestStatus.Cancelled, Start);
        await Ledger.PurgeAsync(Start.AddDays(2), 10, Token);

        Assert.True((await AdmitAsync(Request("b"))).Sequence > first.Sequence);
    }

    [Fact]
    public async Task Failure_during_purge_keeps_request_and_dependents_together()
    {
        await MoveAsync(await AdmitAsync(Request("done")), RequestStatus.Cancelled, Start);
        Ledger.BeforeCommit = () => throw new InvalidOperationException("injected");

        await Assert.ThrowsAsync<InvalidOperationException>(() => Ledger.PurgeAsync(Start.AddDays(2), 10, Token));

        Assert.NotNull(await Open().GetAsync("done", Token));
        Assert.Equal(2, Scalar("SELECT COUNT(*) FROM events"));
    }

    [Fact]
    public void Retention_below_24_hours_is_rejected()
    {
        Assert.Equal(TimeSpan.FromHours(24), RequestRetention.DefaultPeriod);
        Assert.Throws<ArgumentOutOfRangeException>(
            () => new RequestRetention(Ledger, time, TimeSpan.FromHours(24) - TimeSpan.FromTicks(1)));
    }

    [Fact]
    public async Task Purge_does_not_touch_the_history_database()
    {
        var historyPath = Path.Combine(Path.GetDirectoryName(DatabasePath)!, "history.db");
        new SqliteHistoryStore(historyPath).Dispose();
        var before = await File.ReadAllBytesAsync(historyPath, Token);
        await MoveAsync(await AdmitAsync(Request("done")), RequestStatus.Cancelled, Start);

        Assert.Equal(1, await Ledger.PurgeAsync(Start.AddDays(2), 10, Token));

        Assert.Equal(before, await File.ReadAllBytesAsync(historyPath, Token));
        Assert.Throws<NotSupportedException>(() => new SqliteRequestLedger(historyPath));
    }
}
