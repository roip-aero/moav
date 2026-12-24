using Moav.Application.Requests.Abstractions;
using Moav.Application.Requests.Queries;
using Moav.Contracts.Requests;

namespace Moav.Application.Tests.Requests.Sqlite;

public sealed class QueryTests : LedgerFixture
{
    [Fact]
    public async Task Summary_pages_never_decode_stored_payloads()
    {
        var running = await MoveAsync(await AdmitAsync(Request("done")), RequestStatus.Running, Start);
        await MoveAsync(running, RequestStatus.Succeeded, Start, Json("null"));
        await AdmitAsync(Request("pending"));
        // Make either payload unreadable so decoding it fails deterministically.
        Execute("UPDATE requests SET input='invalid', result=CASE WHEN result IS NOT NULL THEN 'invalid' END");

        var service = new RequestQueryService(Ledger);
        var first = await service.ListAsync(new(Limit: 1), Token);
        Assert.False(Assert.Single(first.Items).HasResult);
        var second = await service.ListAsync(new(Limit: 1, Cursor: first.NextCursor), Token);
        var summary = Assert.Single(second.Items);
        Assert.Equal("done", summary.RequestId);
        Assert.True(summary.HasResult);
        Assert.Null(second.NextCursor);
    }

    private async Task<string[]> IdsAsync(RequestQuery query) =>
        [.. (await Ledger.QueryAsync(query, Token)).Items.Select(r => r.Detail.RequestId)];

    [Fact]
    public async Task Each_filter_selects_matching_requests_and_filters_combine()
    {
        await AdmitAsync(Request("base"));
        await AdmitAsync(Request("application", applicationId: "app-2"));
        await AdmitAsync(Request("client", clientId: "client-2"));
        await AdmitAsync(Request("correlation", correlationId: "correlation-2"));
        await AdmitAsync(Request("operation", operationId: "synthetic.other"));
        await AdmitAsync(Request("provider", providerId: "synthetic.second"));
        await AdmitAsync(Request("later", acceptedAt: Start.AddMinutes(1)));
        await MoveAsync(await AdmitAsync(Request("running")), RequestStatus.Running, Start);

        Assert.Equal(["application"], await IdsAsync(new(ApplicationId: "app-2")));
        Assert.Equal(["client"], await IdsAsync(new(ClientId: "client-2")));
        Assert.Equal(["correlation"], await IdsAsync(new(CorrelationId: "correlation-2")));
        Assert.Equal(["operation"], await IdsAsync(new(OperationId: "synthetic.other")));
        Assert.Equal(["provider"], await IdsAsync(new(ProviderId: "synthetic.second")));
        Assert.Equal(["running"], await IdsAsync(new(Status: RequestStatus.Running)));
        Assert.Equal(["later"], await IdsAsync(new(From: Start.AddMinutes(1))));
        Assert.Equal(7, (await IdsAsync(new(To: Start.AddMinutes(1)))).Length);
        Assert.Equal(["later"], await IdsAsync(new(From: Start.AddMinutes(1), To: Start.AddMinutes(2))));
        Assert.Empty(await IdsAsync(new(ApplicationId: "app-2", ClientId: "client-2")));
        Assert.Equal(["running"], await IdsAsync(new("app-1", "client-1", "correlation-1", Start, Start.AddMinutes(1),
            "synthetic.source", "synthetic.echo", RequestStatus.Running)));
        // Filters are values, never SQL.
        Assert.Empty(await IdsAsync(new(ClientId: "' OR 1=1 --")));
    }

    [Fact]
    public async Task Pages_are_bounded_newest_first_and_stable_across_tied_times()
    {
        for (var i = 0; i < 7; i++)
        {
            await AdmitAsync(Request("r" + i, acceptedAt: Start.AddSeconds(i < 5 ? 0 : 1)));
        }

        var seen = new List<string>();
        string? cursor = null;
        var pages = 0;
        do
        {
            var page = await Open().QueryAsync(new(Limit: 3, Cursor: cursor), Token);
            Assert.InRange(page.Items.Length, 1, 3);
            seen.AddRange(page.Items.Select(r => r.Detail.RequestId));
            cursor = page.NextCursor;

            // Newer work arriving between pages must not shift later pages.
            await AdmitAsync(Request("new" + pages++, acceptedAt: Start.AddSeconds(2)));
        }
        while (cursor is not null);

        Assert.Equal(["r6", "r5", "r4", "r3", "r2", "r1", "r0"], seen);
        Assert.Null((await Ledger.QueryAsync(new(Limit: 10), Token)).NextCursor);
    }

    [Fact]
    public async Task Events_are_paged_in_revision_order_without_duplicates()
    {
        var current = await MoveAsync(await AdmitAsync(Request("r1")), RequestStatus.Running, Start);
        for (var i = 0; i < 5; i++)
        {
            current = (await Ledger.RecordProgressAsync(
                new RequestProgressUpdate("r1", current.Detail.Revision, new RequestProgress(i), Start), Token)).Request!;
        }

        var revisions = new List<long>();
        string? cursor = null;
        do
        {
            var page = (await Ledger.ReadEventsAsync("r1", 3, cursor, Token))!;
            Assert.InRange(page.Items.Length, 1, 3);
            revisions.AddRange(page.Items.Select(e => e.Revision));
            cursor = page.NextCursor;
        }
        while (cursor is not null);

        Assert.Equal([1L, 2, 3, 4, 5, 6, 7], revisions);
        Assert.Null(await Ledger.ReadEventsAsync("nope", 3, null, Token));
    }

    [Fact]
    public async Task Invalid_limits_and_cursors_are_rejected()
    {
        await AdmitAsync(Request("r1"));

        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => Ledger.QueryAsync(new(Limit: 0), Token));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => Ledger.QueryAsync(new(Limit: 1001), Token));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => Ledger.ReadEventsAsync("r1", 0, null, Token));
        await Assert.ThrowsAsync<ArgumentException>(() => Ledger.QueryAsync(new(Cursor: "not a cursor"), Token));
        await Assert.ThrowsAsync<ArgumentException>(() => Ledger.QueryAsync(new(Cursor: "MQ=="), Token));
        await Assert.ThrowsAsync<ArgumentException>(() => Ledger.ReadEventsAsync("r1", 1, "x", Token));
    }

    [Fact]
    public async Task Unresolved_work_is_read_in_acceptance_order_after_a_sequence()
    {
        var first = await AdmitAsync(Request("a", acceptedAt: Start.AddSeconds(5)));
        var done = await AdmitAsync(Request("b"));
        var running = await AdmitAsync(Request("c"));
        var cancelling = await AdmitAsync(Request("d"));
        await MoveAsync(done, RequestStatus.Cancelled, Start);
        await MoveAsync(running, RequestStatus.Running, Start);
        await MoveAsync(await MoveAsync(cancelling, RequestStatus.Running, Start),
            RequestStatus.CancellationRequested, Start);

        var all = await Open().ReadUnresolvedAsync(0, 10, Token);
        var rest = await Ledger.ReadUnresolvedAsync(first.Sequence, 1, Token);

        Assert.Equal(["a", "c", "d"], all.Select(r => r.Detail.RequestId));
        Assert.Equal(["c"], rest.Select(r => r.Detail.RequestId));
    }

    [Theory]
    [InlineData("SELECT * FROM requests WHERE idempotency_key='k'")]
    [InlineData("SELECT * FROM requests WHERE request_id='r'")]
    [InlineData("SELECT * FROM requests ORDER BY accepted_at DESC, sequence DESC LIMIT 1")]
    [InlineData("SELECT * FROM requests WHERE application_id='a' ORDER BY accepted_at DESC, sequence DESC")]
    [InlineData("SELECT * FROM requests WHERE client_id='a' ORDER BY accepted_at DESC, sequence DESC")]
    [InlineData("SELECT * FROM requests WHERE correlation_id='a' ORDER BY accepted_at DESC, sequence DESC")]
    [InlineData("SELECT * FROM requests WHERE operation_id='a' ORDER BY accepted_at DESC, sequence DESC")]
    [InlineData("SELECT * FROM requests WHERE status=0 ORDER BY accepted_at DESC, sequence DESC")]
    [InlineData("SELECT * FROM requests WHERE provider_id='a' ORDER BY accepted_at DESC, sequence DESC")]
    [InlineData("SELECT * FROM requests WHERE completed_at IS NULL AND sequence>1 ORDER BY sequence LIMIT 1",
        "request_unresolved")]
    [InlineData("SELECT sequence FROM requests WHERE completed_at IS NOT NULL AND completed_at<1 "
        + "ORDER BY completed_at, sequence", "request_completed")]
    [InlineData("SELECT * FROM events WHERE sequence=1 AND revision>1 ORDER BY revision")]
    public void Request_and_event_queries_use_indexes(string query, string index = "")
    {
        using var db = Raw();
        using var command = db.CreateCommand();
        command.CommandText = "EXPLAIN QUERY PLAN " + query;
        using var row = command.ExecuteReader();

        Assert.True(row.Read());
        var plan = row.GetString(3);
        Assert.Matches("USING .*(INDEX|PRIMARY KEY)", plan);
        // The partial indexes keep recovery and purge from walking the whole retained history.
        Assert.Contains(index, plan, StringComparison.Ordinal);
        Assert.False(row.Read(), "An extra step means a sort outside the index.");
    }
}
