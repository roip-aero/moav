using System.Text.Json;
using Moav.Application.History.Contracts;
using Moav.Application.History.Models;
using Moav.Application.History.Queries;
using Moav.Application.Tests.History.InMemory;
using Moav.Contracts.Catalog;
using Moav.Contracts.Identity;
using Moav.Contracts.Observations;
using Moav.Contracts.Quality;
using Moav.Infrastructure.Sqlite;

namespace Moav.Application.Tests.History.Reading;

public sealed class ReadTests : IDisposable
{
    private readonly DirectoryInfo directory = Directory.CreateTempSubdirectory();
    private string PathName => Path.Combine(directory.FullName, "read.db");
    private static CancellationToken Token => TestContext.Current.CancellationToken;
    private static readonly DateTimeOffset Start = DateTimeOffset.UnixEpoch;
    public void Dispose() => directory.Delete(true);

    private static CatalogManifest Catalog(string revision) => new("1.0", revision, "lab.adapter",
        [new("lab.one", "Lab", revision, [])], [],
        [new("lab.one", "lab.packet", revision, "shape", 1, false, null, [], [])],
        [new("lab.one", "lab.x", "lab.packet", "/x", LogicalValueType.Boolean, "X", null, null, null, null, null, null, [], [])],
        [new("shape", 1, JsonSerializer.SerializeToElement(new { title = revision, type = "object" }))]);

    private static AcceptedOccurrence Row(int number, int source)
    {
        var time = Start.AddSeconds(source);
        var received = Start.AddSeconds(number);
        var report = new ReportObservation("lab.one", null, "lab.packet", "old", 1, null, null, "run", number,
            $"row-{number}", time, received, JsonElement.Parse("""{"x":true,"extra":42}"""), Validity.Valid, ObservationFlags.None);
        return new(report, [new SignalObservation("lab.one", null, "lab.x", "lab.packet", report.ObservationRef, "old", "run",
            number, time, received, time, report.Data.GetProperty("x"), Availability.Present, report.Validity, report.Flags)]);
    }

    [Fact]
    public async Task Drill_down_resolves_the_recorded_revision_and_original_payload()
    {
        using var store = new SqliteHistoryStore(PathName);
        await store.SaveCatalogAsync(Catalog("old"), Token);
        IParentQuery parents = store;
        await store.SetPendingAsync("row-1", true, Token);
        Assert.Equal(ParentStatus.Pending, (await parents.ResolveParentAsync("row-1", Token)).Status);
        await store.WriteBatchAsync([Row(1, 1)], Token);
        await store.SaveCatalogAsync(Catalog("new"), Token);
        var result = await parents.ResolveParentAsync("row-1", Token);
        Assert.Equal(ParentStatus.Committed, result.Status);
        Assert.Equal(42, result.Item!.Occurrence.Report.Data.GetProperty("extra").GetInt32());
        Assert.Equal("old", result.Definition!.DisplayName);
        Assert.Equal("old", result.Schema!.Schema.GetProperty("title").GetString());
        Assert.Equal(ParentStatus.Unknown, (await parents.ResolveParentAsync("ROW-1", Token)).Status);
        await store.ApplyRetentionAsync(new(Start.AddSeconds(2), 1), Token);
        Assert.Equal(ParentStatus.Expired, (await parents.ResolveParentAsync("row-1", Token)).Status);
    }

    [Fact]
    public async Task Recovery_pins_the_high_water_mark_across_pages_and_releases_reads_on_cancellation()
    {
        using var store = new SqliteHistoryStore(PathName);
        using var writer = new SqliteHistoryStore(PathName);
        await store.SaveCatalogAsync(Catalog("old"), Token);
        var after = await store.WriteBatchAsync([Row(1, 3)], Token);
        var end = await store.WriteBatchAsync([Row(2, 2), Row(3, 1)], Token);
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(Token);
        await using var pages = store.RecoverPagesAsync(after, 1, cancellation.Token).GetAsyncEnumerator(Token);
        Assert.True(await pages.MoveNextAsync());
        Assert.Equal("row-2", Assert.Single(pages.Current.Items).Occurrence.Report.ObservationRef);
        await writer.WriteBatchAsync([Row(4, 0)], Token);
        Assert.True(await pages.MoveNextAsync());
        Assert.Equal(end, pages.Current.Through);
        Assert.Equal("row-3", Assert.Single(Assert.Single(pages.Current.Items).Occurrence.Signals).ObservationRef);
        Assert.False(await pages.MoveNextAsync());

        await using var interrupted = store.RecoverPagesAsync(after, 1, cancellation.Token).GetAsyncEnumerator(Token);
        Assert.True(await interrupted.MoveNextAsync());
        cancellation.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () => await interrupted.MoveNextAsync());
        using var exclusive = File.Open(PathName, FileMode.Open, FileAccess.Read, FileShare.None);
    }

    [Fact]
    public async Task Held_wal_reader_keeps_its_snapshot_while_an_independent_writer_commits()
    {
        using var store = new SqliteHistoryStore(PathName);
        using var writer = new SqliteHistoryStore(PathName);
        await writer.SaveCatalogAsync(Catalog("old"), Token);
        var before = await writer.WriteBatchAsync([Row(1, 2)], Token);
        using var reader = store.OpenReader();
        using var snapshot = reader.BeginTransaction(deferred: true);
        Assert.Equal(before, SqliteHistoryStore.Boundary(snapshot));
        var after = await writer.WriteBatchAsync([Row(2, 1)], Token);
        Assert.NotEqual(before, after);
        Assert.Equal(before, SqliteHistoryStore.Boundary(snapshot));
        Assert.Equal(after, await store.GetPositionAsync(Token));
        var query = new RawQuery<ReportStreamKey>([new("lab.one", null, "lab.packet")], Start, Start.AddSeconds(3));
        var frozen = await store.QueryReportsAsync(query with { Boundary = before }, Token);
        Assert.Equal("row-1", Assert.Single(Assert.Single(frozen.Series).Items).Observation.ObservationRef);
        var live = await store.QueryReportsAsync(query, Token);
        Assert.Equal(["row-2", "row-1"], Assert.Single(live.Series).Items.Select(i => i.Observation.ObservationRef));
    }

    [Theory]
    [InlineData("signal", "source")]
    [InlineData("signal", "received")]
    [InlineData("report", "source")]
    [InlineData("report", "received")]
    public void Range_plan_seeks_by_stream_and_clock_in_order(string kind, string clock)
    {
        using var store = new SqliteHistoryStore(PathName);
        using var reader = store.OpenReader();
        using var command = reader.CreateCommand();
        // A signal is read through its report stream and then by (position, signal).
        var signal = kind == "signal";
        var table = signal
            ? $"reports t INDEXED BY report_{clock} CROSS JOIN signals s ON s.position=t.position AND s.signal=$id"
            : "reports t";
        var value = signal ? "s.value,t.revision" : "t.payload,t.revision";
        var flags = signal ? "s.flags" : "t.flags";
        command.CommandText = $"""
            EXPLAIN QUERY PLAN SELECT t.position,{value},i.ref
            FROM {table} JOIN identities i ON i.position=t.position
            WHERE t.provider=$provider AND t.entity IS $entity AND t.report={(signal ? "$report" : "$id")}
            AND t.position<=$end AND ({flags} & $required)=$required AND ({flags} & $excluded)=0
            AND t.{clock}>=$from AND t.{clock}<$to ORDER BY t.{clock},t.position LIMIT $limit
            """;
        foreach (var name in new[] { "$provider", "$entity", "$id", "$report", "$end", "$required", "$excluded", "$from", "$to", "$limit" })
        {
            command.Parameters.AddWithValue(name, DBNull.Value);
        }
        using var plan = command.ExecuteReader();
        var steps = new List<string>();
        while (plan.Read())
        {
            steps.Add(plan.GetString(3));
        }
        Assert.Contains(steps, s => s.Contains($"SEARCH t USING INDEX report_{clock}", StringComparison.Ordinal)
            && s.Contains($"{clock}>?", StringComparison.Ordinal));
        Assert.DoesNotContain(steps, s => s.Contains("TEMP B-TREE", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("01")]
    [InlineData("-1")]
    [InlineData("1 ")]
    [InlineData("2")]
    [InlineData("invalid")]
    public async Task Recovery_rejects_noncanonical_or_future_checkpoints(string malformed)
    {
        using var store = new SqliteHistoryStore(PathName);
        await store.SaveCatalogAsync(Catalog("old"), Token);
        var end = await store.WriteBatchAsync([Row(1, 1)], Token);
        var invalid = end with { Token = malformed };
        Assert.Equal(PositionStatus.Invalid, (await store.RecoverAsync(new(invalid, end), Token)).Status);
        Assert.Equal(PositionStatus.Invalid, (await store.RecoverAsync(new(null, invalid), Token)).Status);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Streams_share_a_limit_and_keep_separate_predecessors_on_each_clock(bool sqlite)
    {
        using var disk = sqlite ? new SqliteHistoryStore(PathName) : null;
        IHistoryStore store = sqlite ? disk! : new MemoryHistory();
        var catalog = Catalog("old");
        string[] origins = ["lab.one", "lab.two"];
        await store.SaveCatalogAsync(catalog with
        {
            Sources = [.. origins.Select(p => new SourceDescriptor(p, p, "old", []))],
            Entities = [new("lab.one", "a", "A"), new("lab.one", "b", "B"), new("lab.two", "a", "A")],
            Reports = [.. origins.Select(p => catalog.Reports[0] with { ProviderId = p, EntityScoped = true })],
            Signals = [.. origins.Select(p => catalog.Signals[0] with { ProviderId = p })],
        }, Token);

        static AcceptedOccurrence Sample(int number, string provider, string entity, int? source)
        {
            var row = Row(number, source ?? number);
            var time = source.HasValue ? row.Report.SourceTimestamp : null;
            var flags = source.HasValue ? ObservationFlags.None : ObservationFlags.SourceTimeUnavailable;
            return new(row.Report with { ProviderId = provider, EntityId = entity, SourceTimestamp = time, Flags = flags },
                [row.Signals[0] with { ProviderId = provider, EntityId = entity, SourceTimestamp = time, Flags = flags }]);
        }

        await store.WriteBatchAsync([
            Sample(1, "lab.one", "a", 1), Sample(2, "lab.one", "b", 2), Sample(3, "lab.two", "a", 3),
            Sample(4, "lab.two", "a", 5), Sample(5, "lab.one", "a", 4), Sample(6, "lab.one", "b", null),
            Sample(7, "lab.one", "b", 5), Sample(8, "lab.one", "a", 8)
        ], Token);
        var query = new RawQuery<StreamKey>(
            [new("lab.one", "a", "lab.x"), new("lab.one", "b", "lab.x"), new("lab.two", "a", "lab.x")],
            Start.AddSeconds(4), Start.AddSeconds(8), IncludePrevious: true);
        var reports = new RawQuery<ReportStreamKey>(
            [.. query.Streams.Select(k => new ReportStreamKey(k.ProviderId, k.EntityId, "lab.packet"))],
            query.From, query.To, IncludePrevious: true);
        await VerifyPagesAsync<StreamKey, SignalObservation>(query, store.QuerySignalsAsync, o => o.ObservationRef);
        await VerifyPagesAsync<ReportStreamKey, ReportObservation>(reports, store.QueryReportsAsync, o => o.ObservationRef);

        static async Task VerifyPagesAsync<TKey, T>(RawQuery<TKey> selection,
            Func<RawQuery<TKey>, CancellationToken, Task<RawPage<TKey, T>>> read, Func<T, string> identity) where TKey : notnull
        {
            IEnumerable<HistoryItem<T>> Ordered(RawPage<TKey, T> page) =>
                page.Series.SelectMany(s => s.Previous is null ? s.Items : s.Items.Insert(0, s.Previous))
                    .OrderBy(i => i.Timestamp).ThenBy(i => identity(i.Observation), StringComparer.Ordinal);

            var reference = Ordered(await read(selection, Token)).Select(i => identity(i.Observation)).ToArray();
            Assert.Equal(["row-1", "row-2", "row-3", "row-5", "row-4", "row-7"], reference);
            foreach (int size in new[] { 1, 2, 10000 })
            {
                var request = selection with { Limit = size };
                var ids = new List<string>();
                while (true)
                {
                    var page = await read(request, Token);
                    Assert.Equal(1, page.MissingSourceCount);
                    var rows = Ordered(page).ToArray();
                    Assert.Equal(Math.Min(size, reference.Length - ids.Count), rows.Length);
                    Assert.All(page.Series, s => Assert.All(s.Items, i => Assert.True(i.Timestamp >= selection.From)));
                    ids.AddRange(rows.Select(i => identity(i.Observation)));
                    Assert.Equal(ids.Count < reference.Length, page.Truncated);
                    Assert.Equal(page.Truncated, page.Next != null);
                    if (!page.Truncated) { break; }
                    request = request with { Boundary = page.Boundary, After = page.Next };
                }
                Assert.Equal(reference, ids);
            }
        }

        var source = await store.QueryReportsAsync(reports, Token);
        Assert.Equal(1, source.MissingSourceCount);
        Assert.Equal(["row-1", "row-2", "row-3"], source.Series.Select(s => s.Previous!.Observation.ObservationRef));
        Assert.Equal(["row-5", "row-7", "row-4"], source.Series.Select(s => Assert.Single(s.Items).Observation.ObservationRef));
        var limited = await store.QuerySignalsAsync(query with { Limit = 5 }, Token);
        Assert.True(limited.Truncated);
        Assert.Equal(1, limited.MissingSourceCount);
        Assert.Equal(["row-1", "row-2", "row-3"], limited.Series.Select(s => s.Previous!.Observation.ObservationRef));
        Assert.Empty(limited.Series[1].Items);
        Assert.Equal(["row-5", "row-4"], limited.Series.SelectMany(s => s.Items).Select(i => i.Observation.ObservationRef));
        var received = await store.QuerySignalsAsync(query with { TimeBasis = HistoryClock.Received }, Token);
        Assert.Equal(["row-6", "row-7"], received.Series[1].Items.Select(i => i.Observation.ObservationRef));
        Assert.False(received.Series[1].Items[0].UsedReceiptFallback);
        var effective = await store.QueryReportsAsync(reports with { TimeBasis = HistoryClock.Effective }, Token);
        Assert.Equal(["row-7", "row-6"], effective.Series[1].Items.Select(i => i.Observation.ObservationRef));
        Assert.True(effective.Series[1].Items[1].UsedReceiptFallback);
        Assert.Equal(Start.AddSeconds(6), effective.Series[1].Items[1].Timestamp);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Tied_children_resume_in_ordinal_order_on_every_clock(bool sqlite)
    {
        using var disk = sqlite ? new SqliteHistoryStore(PathName) : null;
        IHistoryStore store = sqlite ? disk! : new MemoryHistory();
        var catalog = Catalog("old");
        await store.SaveCatalogAsync(catalog with { Signals = [catalog.Signals[0], catalog.Signals[0] with { Id = "lab.y" }] }, Token);
        static AcceptedOccurrence Pair(int index)
        {
            var row = Row(index, 1);
            return new(row.Report, [row.Signals[0] with { SignalId = "lab.y" }, row.Signals[0]]);
        }
        await store.WriteBatchAsync([Pair(1), Pair(2)], Token);
        foreach (var clock in Enum.GetValues<HistoryClock>())
        {
            var query = new RawQuery<StreamKey>([new("lab.one", null, "lab.y"), new("lab.one", null, "lab.x")],
                Start, Start.AddSeconds(3), clock, Limit: 1);
            foreach (string expected in new[] { "row-1/lab.x", "row-1/lab.y", "row-2/lab.x", "row-2/lab.y" })
            {
                var page = await store.QuerySignalsAsync(query, Token);
                var observation = Assert.Single(page.Series.SelectMany(s => s.Items)).Observation;
                Assert.Equal(expected, observation.ObservationRef + "/" + observation.SignalId);
                Assert.Equal(expected != "row-2/lab.y", page.Truncated);
                query = query with { Boundary = page.Boundary, After = page.Next };
            }
        }
    }

    [Theory]
    [InlineData(1, 240000)]
    [InlineData(256, 512)]
    public async Task Recovery_limits_payload_and_child_bytes_without_splitting_occurrences(int count, int size)
    {
        using var store = new SqliteHistoryStore(PathName);
        var catalog = Catalog("old");
        var descriptors = Enumerable.Range(0, count).Select(i => catalog.Signals[0] with { Id = $"s{i}", ValueType = LogicalValueType.String }).ToArray();
        await store.SaveCatalogAsync(catalog with { Signals = [.. descriptors] }, Token);
        var data = JsonSerializer.SerializeToElement(new { x = new string('a', size) });
        AcceptedOccurrence Large(int index)
        {
            var row = Row(index, index);
            return new(row.Report with { Data = data }, descriptors.Select(d => row.Signals[0] with { SignalId = d.Id, Value = data.GetProperty("x") }));
        }
        var end = await store.WriteBatchAsync([.. Enumerable.Range(1, 40).Select(Large)], Token);
        var page = await store.RecoverAsync(new(null, end), Token);
        Assert.True(page.HasMore);
        int seen = 0;
        while (true)
        {
            Assert.NotEmpty(page.Items);
            foreach (var item in page.Items)
            {
                Assert.Equal(++seen, item.Occurrence.Report.IngestionSequence);
                Assert.Equal(count, item.Occurrence.Signals.Length);
            }
            if (!page.HasMore) { break; }
            page = await store.RecoverAsync(new(page.Items[^1].Position, end), Token);
        }
        Assert.Equal(40, seen);
    }

    [Fact]
    public async Task Cancellation_interrupts_an_executing_statement_and_releases_the_snapshot()
    {
        using var store = new SqliteHistoryStore(PathName);
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(Token);
        int calls = 0;
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => store.ReadAsync(tx =>
        {
            var db = tx.Connection!;
            db.CreateFunction("visit", (long n) =>
            {
                if (++calls == 10)
                {
                    cancellation.Cancel();
                }
                return n;
            });
            using var command = db.CreateCommand();
            command.Transaction = tx;
            command.CommandText = """
                WITH RECURSIVE numbers(n) AS (SELECT high FROM storage UNION ALL SELECT n+1 FROM numbers WHERE n<10000)
                SELECT sum(visit(n)) FROM numbers
                """;
            return command.ExecuteScalar();
        }, cancellation.Token));
        Assert.InRange(calls, 10, 100);
        using var exclusive = File.Open(PathName, FileMode.Open, FileAccess.Read, FileShare.None);
    }

    [Fact]
    public async Task Unclean_reopen_certifies_only_the_checkpointed_interval()
    {
        var checkpoint = Start.AddSeconds(2);
        using (var store = new SqliteHistoryStore(PathName))
        {
            await store.SaveCatalogAsync(Catalog("old"), Token);
            await store.RecordLifecycleAsync(new("run", RecorderEvent.Started, Start), Token);
            await store.WriteBatchAsync([Row(1, 1)], Token);
            await store.RecordLifecycleAsync(new("run", RecorderEvent.Checkpoint, checkpoint), Token);
            await store.SetPendingAsync("row-2", true, Token);
        }
        using var reopened = new SqliteHistoryStore(PathName);
        await reopened.RecordLifecycleAsync(new("next", RecorderEvent.Started, Start.AddSeconds(4)), Token);
        Assert.Equal(CoverageStatus.Complete, (await reopened.GetCoverageAsync(new(Start, checkpoint), Token)).Status);
        Assert.Equal(CoverageStatus.Unknown, (await reopened.GetCoverageAsync(new(checkpoint, Start.AddSeconds(4)), Token)).Status);
    }
}
