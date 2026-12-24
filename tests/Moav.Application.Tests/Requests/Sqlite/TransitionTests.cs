using Moav.Application.Requests.Abstractions;
using Moav.Contracts.Requests;

namespace Moav.Application.Tests.Requests.Sqlite;

public sealed class TransitionTests : LedgerFixture
{
    [Fact]
    public async Task Reopening_preserves_events_progress_explicit_null_result_context_and_late_evidence()
    {
        var accepted = await AdmitAsync(Request("r1"));
        var running = await MoveAsync(accepted, RequestStatus.Running, Start.AddSeconds(1));
        var progress = new RequestProgress(40, "sampling", "Synthetic progress");
        var progressed = await Ledger.RecordProgressAsync(
            new RequestProgressUpdate("r1", running.Detail.Revision, progress, Start.AddSeconds(2)), Token);
        var cancelling = await MoveAsync(progressed.Request!, RequestStatus.CancellationRequested, Start.AddSeconds(3));
        var done = await MoveAsync(cancelling, RequestStatus.Succeeded, Start.AddSeconds(4), Json("null"));
        var evidence = new LateEvidence("r1", Start.AddSeconds(5), "LATE_RESULT", "Invented late result");
        await Ledger.RecordLateEvidenceAsync(evidence, Token);

        var reopened = Open();
        var stored = (await reopened.GetAsync("r1", Token))!;
        var events = (await reopened.ReadEventsAsync("r1", 100, null, Token))!.Items;

        Assert.Equal(accepted.Context, stored.Context);
        Assert.Equal((RequestStatus.Succeeded, 5L), (stored.Detail.Status, stored.Detail.Revision));
        Assert.Equal(done.Detail.UpdatedAt, stored.Detail.UpdatedAt);
        Assert.Equal(progress, stored.Detail.Progress);
        Assert.Equal(Start.AddSeconds(3), stored.Detail.CancellationRequestedAt);
        Assert.Equal(Start.AddSeconds(4), stored.Detail.Outcome!.CompletedAt);
        Assert.Equal(System.Text.Json.JsonValueKind.Null, stored.Detail.Outcome.Result!.Value.ValueKind);
        Assert.Equal([1L, 2, 3, 4, 5], events.Select(e => e.Revision));
        Assert.Equal(
            [
                RequestStatus.Accepted, RequestStatus.Running, RequestStatus.Running,
                RequestStatus.CancellationRequested, RequestStatus.Succeeded,
            ],
            events.Select(e => e.Status));
        Assert.Equal([null, null, progress, null, null], events.Select(e => e.Progress));
        Assert.Equal([false, false, false, false, true], events.Select(e => e.HasResult));
        Assert.Equal(evidence, Assert.Single(await reopened.ReadLateEvidenceAsync("r1", Token)));
    }

    [Fact]
    public async Task Failure_outcome_keeps_error_and_uncertainty_without_a_result()
    {
        var running = await MoveAsync(await AdmitAsync(Request("r1")), RequestStatus.Running, Start);
        var error = new RequestError("PROVIDER_OUTPUT_INVALID", "Synthetic invalid output");

        var failed = await Ledger.TransitionAsync(
            new RequestTransition("r1", running.Detail.Revision, RequestStatus.Failed, Start, Error: error,
                EffectUncertain: true),
            Token);
        var stored = (await Open().GetAsync("r1", Token))!;

        Assert.Equal(error, failed.Event!.Error);
        Assert.Equal(error, stored.Detail.Outcome!.Error);
        Assert.True(stored.Detail.Outcome.EffectUncertain);
        Assert.Null(stored.Detail.Outcome.Result);
    }

    [Fact]
    public async Task Writes_report_stale_revisions_forbidden_changes_and_unknown_requests()
    {
        var accepted = await AdmitAsync(Request("r1"));
        var progress = new RequestProgress(10);

        var early = await Ledger.RecordProgressAsync(new RequestProgressUpdate("r1", 1, progress, Start), Token);
        var skipped = await Ledger.TransitionAsync(
            new RequestTransition("r1", 1, RequestStatus.Succeeded, Start, Json("1")), Token);
        await MoveAsync(accepted, RequestStatus.Cancelled, Start);
        var stale = await Ledger.TransitionAsync(new RequestTransition("r1", 1, RequestStatus.Running, Start), Token);
        var terminal = await Ledger.TransitionAsync(new RequestTransition("r1", 2, RequestStatus.Failed, Start), Token);
        var unknown = await Ledger.TransitionAsync(new RequestTransition("nope", 1, RequestStatus.Running, Start), Token);
        var unknownProgress = await Ledger.RecordProgressAsync(
            new RequestProgressUpdate("nope", 1, progress, Start), Token);

        Assert.Equal(TransitionDisposition.Forbidden, early.Disposition);
        Assert.Equal(TransitionDisposition.Forbidden, skipped.Disposition);
        Assert.Equal((TransitionDisposition.RevisionConflict, RequestStatus.Cancelled),
            (stale.Disposition, stale.Request!.Detail.Status));
        Assert.Equal(TransitionDisposition.Forbidden, terminal.Disposition);
        Assert.Null(terminal.Event);
        Assert.Equal(new TransitionResult(TransitionDisposition.NotFound), unknown);
        Assert.Equal(new TransitionResult(TransitionDisposition.NotFound), unknownProgress);
        Assert.Equal(2, Scalar("SELECT COUNT(*) FROM events"));
    }

    [Fact]
    public async Task Progress_is_forbidden_when_the_operation_does_not_support_it()
    {
        var running = await MoveAsync(
            await AdmitAsync(Request("r1", supportsProgress: false)), RequestStatus.Running, Start);

        var result = await Ledger.RecordProgressAsync(
            new RequestProgressUpdate("r1", running.Detail.Revision, new RequestProgress(1), Start), Token);

        Assert.Equal(TransitionDisposition.Forbidden, result.Disposition);
    }

    [Fact]
    public async Task Inconsistent_transition_content_is_rejected()
    {
        await AdmitAsync(Request("r1"));
        var error = new RequestError("X", "Synthetic");

        foreach (var transition in new[]
        {
            new RequestTransition("r1", 1, RequestStatus.Running, Start, Json("1")),
            new RequestTransition("r1", 1, RequestStatus.Running, Start, Error: error),
            new RequestTransition("r1", 1, RequestStatus.Running, Start, EffectUncertain: true),
            new RequestTransition("r1", 1, RequestStatus.Succeeded, Start),
            new RequestTransition("r1", 1, RequestStatus.Succeeded, Start, Json("1"), error),
        })
        {
            await Assert.ThrowsAsync<ArgumentException>(() => Ledger.TransitionAsync(transition, Token));
        }
    }

    [Fact]
    public async Task Competing_writers_cannot_both_commit_the_same_revision()
    {
        const int Writers = 8;
        await MoveAsync(await AdmitAsync(Request("r1")), RequestStatus.Running, Start);
        var ledgers = Enumerable.Range(0, Writers).Select(_ => Open()).ToArray();
        using var barrier = new Barrier(Writers);

        var results = await Task.WhenAll(Enumerable.Range(0, Writers).Select(i => Task.Factory.StartNew(
            () =>
            {
                Assert.True(barrier.SignalAndWait(TimeSpan.FromSeconds(30)));
                return i % 2 == 0
                    ? ledgers[i].TransitionAsync(
                        new RequestTransition("r1", 2, RequestStatus.Succeeded, Start, Json("1")), Token)
                    : ledgers[i].RecordProgressAsync(
                        new RequestProgressUpdate("r1", 2, new RequestProgress(i), Start), Token);
            },
            Token, TaskCreationOptions.LongRunning, TaskScheduler.Default).Unwrap()));

        Assert.Single(results, r => r.Disposition == TransitionDisposition.Committed);
        Assert.Equal(Writers - 1, results.Count(r => r.Disposition == TransitionDisposition.RevisionConflict));
        Assert.Equal(3, (await Ledger.GetAsync("r1", Token))!.Detail.Revision);
        Assert.Equal(3, Scalar("SELECT COUNT(*) FROM events"));
    }

    [Fact]
    public async Task Failed_event_append_rolls_back_the_state_change()
    {
        await AdmitAsync(Request("r1"));
        Execute("CREATE TRIGGER inject BEFORE INSERT ON events BEGIN SELECT RAISE(ABORT,'injected'); END");

        await Assert.ThrowsAsync<RequestLedgerUnavailableException>(
            () => Ledger.TransitionAsync(new RequestTransition("r1", 1, RequestStatus.Running, Start), Token));

        var stored = (await Open().GetAsync("r1", Token))!;
        Assert.Equal((RequestStatus.Accepted, 1L), (stored.Detail.Status, stored.Detail.Revision));
    }

    [Fact]
    public async Task Late_evidence_never_changes_the_request_and_is_ignored_for_unknown_requests()
    {
        var cancelled = await MoveAsync(await AdmitAsync(Request("r1")), RequestStatus.Cancelled, Start);

        await Ledger.RecordLateEvidenceAsync(new LateEvidence("r1", Start, "A", "first"), Token);
        await Ledger.RecordLateEvidenceAsync(new LateEvidence("r1", Start, "B", "second"), Token);
        await Ledger.RecordLateEvidenceAsync(new LateEvidence("nope", Start, "A", "orphan"), Token);

        Assert.Equal(["A", "B"], (await Ledger.ReadLateEvidenceAsync("r1", Token)).Select(e => e.Code));
        Assert.Empty(await Ledger.ReadLateEvidenceAsync("nope", Token));
        Assert.Equal(cancelled.Detail.Revision, (await Ledger.GetAsync("r1", Token))!.Detail.Revision);
        Assert.Equal(2, Scalar("SELECT COUNT(*) FROM events"));
    }
}
