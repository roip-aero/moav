using Moav.Application.Requests.Abstractions;
using Moav.Contracts.Requests;
using Moav.Infrastructure.Sqlite.Requests;

namespace Moav.Application.Tests.Requests.Sqlite;

public sealed class AdmissionTests : LedgerFixture
{
    [Fact]
    public async Task Admission_commits_request_context_and_first_event_that_survive_reopening()
    {
        var offered = Request("r1", input: """{"big":12345678901234567890.50,"text":"a\u0000b","none":null}""");

        var result = await Ledger.AdmitAsync(offered, 10, Token);
        var stored = await Open().GetAsync("r1", Token);
        var events = await Open().ReadEventsAsync("r1", 10, null, Token);

        Assert.Equal(AdmissionDisposition.Accepted, result.Disposition);
        Assert.NotNull(stored);
        Assert.Equal(result.Request!.Sequence, stored.Sequence);
        Assert.Equal(offered.Context, stored.Context);
        Assert.Equal("fingerprint-1", stored.Fingerprint);
        var detail = stored.Detail;
        Assert.Equal(("r1", "synthetic.source", "synthetic.echo", 2), (detail.RequestId, detail.ProviderId,
            detail.OperationId, detail.OperationVersion));
        Assert.Equal((RequestStatus.Accepted, 1L), (detail.Status, detail.Revision));
        Assert.Equal((offered.AcceptedAt, offered.Deadline, offered.AcceptedAt),
            (detail.AcceptedAt, detail.Deadline, detail.UpdatedAt));
        Assert.Equal(("unit-x", "correlation-1", "app-1", "client-1"),
            (detail.EntityId, detail.CorrelationId, detail.ApplicationId, detail.ClientId));
        Assert.Equal(offered.Submission.Input.GetRawText(), detail.Input.GetRawText());
        Assert.Null(detail.Outcome);
        Assert.Null(detail.Progress);
        var first = Assert.Single(events!.Items);
        Assert.Equal(result.Event, first);
        Assert.Equal((1L, RequestStatus.Accepted, false), (first.Revision, first.Status, first.HasResult));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Failure_before_commit_leaves_nothing_visible(bool failInsideEventInsert)
    {
        var failing = Open();
        if (failInsideEventInsert)
        {
            Execute("CREATE TRIGGER inject BEFORE INSERT ON events BEGIN SELECT RAISE(ABORT,'injected'); END");
            await Assert.ThrowsAsync<RequestLedgerUnavailableException>(
                () => failing.AdmitAsync(Request("r1"), 10, Token));
            Execute("DROP TRIGGER inject");
        }
        else
        {
            failing.BeforeCommit = () => throw new InvalidOperationException("injected");
            await Assert.ThrowsAsync<InvalidOperationException>(() => failing.AdmitAsync(Request("r1"), 10, Token));
        }

        var reopened = Open();
        Assert.Null(await reopened.GetAsync("r1", Token));
        Assert.Null(await reopened.FindByKeyAsync("key-r1", Token));
        Assert.Null(await reopened.ReadEventsAsync("r1", 10, null, Token));
        Assert.Equal(0, Scalar("SELECT (SELECT COUNT(*) FROM requests)+(SELECT COUNT(*) FROM events)"));
        Assert.Equal(AdmissionDisposition.Accepted, (await reopened.AdmitAsync(Request("r1"), 10, Token)).Disposition);
    }

    [Fact]
    public async Task Concurrent_equivalent_submissions_produce_one_identity_and_one_event()
    {
        const int Count = 32;
        SqliteRequestLedger[] ledgers = [Ledger, Open(), Open(), Open()];
        using var barrier = new Barrier(Count);

        var results = await Task.WhenAll(Enumerable.Range(0, Count).Select(i => Task.Factory.StartNew(
            () =>
            {
                Assert.True(barrier.SignalAndWait(TimeSpan.FromSeconds(30)));
                return ledgers[i % ledgers.Length].AdmitAsync(Request("r" + i, key: "shared"), 100, Token);
            },
            Token, TaskCreationOptions.LongRunning, TaskScheduler.Default).Unwrap()));

        var winner = Assert.Single(results, r => r.Disposition == AdmissionDisposition.Accepted);
        Assert.Equal(Count - 1, results.Count(r => r.Disposition == AdmissionDisposition.Replayed));
        Assert.All(results, r => Assert.Equal(winner.Request!.Detail.RequestId, r.Request!.Detail.RequestId));
        Assert.Equal(1, Scalar("SELECT COUNT(*) FROM requests"));
        Assert.Equal(1, Scalar("SELECT COUNT(*) FROM events"));
    }

    [Fact]
    public async Task Conflicting_content_cannot_overwrite_the_winner()
    {
        await AdmitAsync(Request("r1", key: "shared"));

        var conflict = await Ledger.AdmitAsync(
            Request("r2", key: "shared", fingerprint: "other", input: """{"count":6}"""), 10, Token);

        Assert.Equal(new AdmissionResult(AdmissionDisposition.KeyConflict), conflict);
        var winner = await Ledger.FindByKeyAsync("shared", Token);
        Assert.Equal(("r1", "fingerprint-1"), (winner!.Detail.RequestId, winner.Fingerprint));
        Assert.Equal("""{"count":5}""", winner.Detail.Input.GetRawText());
        Assert.Equal(1, Scalar("SELECT COUNT(*) FROM events"));
    }

    [Fact]
    public async Task Existing_keys_resolve_when_pending_capacity_is_exhausted()
    {
        var first = await AdmitAsync(Request("r1"));

        var full = await Ledger.AdmitAsync(Request("r2"), 1, Token);
        var replay = await Ledger.AdmitAsync(Request("r3", key: "key-r1"), 1, Token);
        var conflict = await Ledger.AdmitAsync(Request("r4", key: "key-r1", fingerprint: "other"), 0, Token);

        Assert.Equal(new AdmissionResult(AdmissionDisposition.CapacityExhausted), full);
        Assert.Equal(AdmissionDisposition.Replayed, replay.Disposition);
        Assert.Null(replay.Event);
        Assert.Equal(AdmissionDisposition.KeyConflict, conflict.Disposition);

        // Only Accepted work is pending.
        await MoveAsync(first, RequestStatus.Running, Start);
        Assert.Equal(AdmissionDisposition.Accepted, (await Ledger.AdmitAsync(Request("r2"), 1, Token)).Disposition);
    }

    [Fact]
    public async Task Concurrent_distinct_submissions_never_exceed_the_pending_limit()
    {
        var results = await Task.WhenAll(Enumerable.Range(0, 32)
            .Select(i => Task.Run(() => Ledger.AdmitAsync(Request("r" + i), 5, Token), Token)));

        Assert.Equal(5, results.Count(r => r.Disposition == AdmissionDisposition.Accepted));
        Assert.Equal(27, results.Count(r => r.Disposition == AdmissionDisposition.CapacityExhausted));
    }

    [Fact]
    public async Task Cancelled_admission_commits_nothing()
    {
        using var source = new CancellationTokenSource();
        Ledger.BeforeCommit = source.Cancel;

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => Ledger.AdmitAsync(Request("r1"), 10, source.Token));

        Assert.Equal(0, Scalar("SELECT COUNT(*) FROM requests"));
    }

    [Fact]
    public async Task Database_is_versioned_and_refuses_foreign_or_newer_files()
    {
        Assert.Equal(1, Scalar("PRAGMA user_version"));
        await AdmitAsync(Request("r1"));
        Assert.NotNull(await Open().GetAsync("r1", Token));

        Execute("PRAGMA user_version=99");
        Assert.Throws<NotSupportedException>(Open);
        Execute("PRAGMA user_version=1; PRAGMA application_id=0");
        Assert.Throws<NotSupportedException>(Open);
    }

    [Fact]
    public void Unreadable_file_reports_the_ledger_unavailable()
    {
        var path = DatabasePath + ".corrupt";
        File.WriteAllText(path, new string('x', 4096));

        Assert.Throws<RequestLedgerUnavailableException>(() => new SqliteRequestLedger(path));
    }

    [Fact]
    public async Task Locked_or_missing_database_reports_the_ledger_unavailable()
    {
        var ledger = new SqliteRequestLedger(DatabasePath, busyTimeoutSeconds: 1);
        using (var blocker = Raw())
        {
            using var transaction = blocker.BeginTransaction();
            await Assert.ThrowsAsync<RequestLedgerUnavailableException>(
                () => ledger.AdmitAsync(Request("r1"), 10, Token));
        }

        File.Delete(DatabasePath);
        await Assert.ThrowsAsync<RequestLedgerUnavailableException>(() => ledger.GetAsync("r1", Token));
        await Assert.ThrowsAsync<RequestLedgerUnavailableException>(
            () => ledger.AdmitAsync(Request("r1"), 10, Token));
        Assert.False(File.Exists(DatabasePath));
    }
}
