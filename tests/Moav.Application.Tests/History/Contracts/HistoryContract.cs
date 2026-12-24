using System.Text.Json;
using Moav.Application.History.Contracts;
using Moav.Application.History.Models;
using Moav.Contracts.Catalog;
using Moav.Contracts.Identity;
using Moav.Contracts.Observations;
using Moav.Contracts.Quality;
using Moav.Contracts.Subscriptions;

namespace Moav.Application.Tests.History.Contracts;

public abstract class HistoryContract
{
    protected abstract IHistoryStore CreateStore();
    private static CancellationToken Token => TestContext.Current.CancellationToken;
    private static readonly DateTimeOffset Start = DateTimeOffset.UnixEpoch;

    private static AcceptedOccurrence Sample(int index)
    {
        var time = Start.AddSeconds(index);
        var report = new ReportObservation("test.one", "a", "test.packet", "r1", 1, "run", $"id-{index}", "gateway",
            index, $"ref-{index}", time, time, JsonElement.Parse("""{"n":"18446744073709551615"}"""), Validity.Valid, ObservationFlags.None);
        return Occurrence(report);
    }

    private static AcceptedOccurrence Occurrence(ReportObservation report)
    {
        var present = report.Data.TryGetProperty("n", out var n);
        var availability = !present ? Availability.Absent : n.ValueKind == JsonValueKind.Null ? Availability.Null : Availability.Present;
        var signal = new SignalObservation(report.ProviderId, report.EntityId, "test.number", report.ReportId, report.ObservationRef,
            report.CatalogRevision, report.GatewaySessionId, report.IngestionSequence, report.SourceTimestamp, report.ReceivedTimestamp,
            report.SourceTimestamp ?? report.ReceivedTimestamp, present ? n : null, availability, report.Validity, report.Flags);
        return new(report, [signal], 7);
    }

    [Fact]
    public async Task Cancelled_batch_preserves_previous_boundary_and_complete_occurrence()
    {
        var store = await OpenAsync();
        var first = await store.WriteBatchAsync([Sample(1)], Token);
        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => store.WriteBatchAsync([Sample(2)], cancelled.Token));
        Assert.Equal(first, await store.GetPositionAsync(Token));
        var item = Assert.Single((await store.RecoverAsync(new(null, first), Token)).Items);
        Assert.Equal(first, item.Position);
        Assert.Equal(7, item.Occurrence.SyntheticSessionGeneration);
        Assert.Equal("18446744073709551615", Assert.Single(item.Occurrence.Signals).Value!.Value.GetString());
    }

    private static readonly StreamKey A = new("test.one", "a", "test.number");

    private static IEnumerable<AcceptedOccurrence> Golden()
    {
        var path = Path.Combine(AppContext.BaseDirectory, "fixtures", "history", "accepted.json");
        var index = 0;
        foreach (var row in JsonElement.Parse(File.ReadAllText(path)).EnumerateArray())
        {
            var report = Sample(++index).Report with
            {
                ProviderId = row[0].GetString()!,
                EntityId = row[1].GetString(),
                CatalogRevision = row[2].GetString()!,
                ObservationId = row[3].GetString(),
                SourceTimestamp = row[4].ValueKind == JsonValueKind.Null ? null : Start.AddSeconds(row[4].GetInt32()),
                Flags = Enum.Parse<ObservationFlags>(row[5].GetString()!),
                Data = row[6],
                GatewaySessionId = index > 5 ? "restart" : "gateway",
                IngestionSequence = index > 5 ? index - 5 : index,
            };
            yield return Occurrence(report);
        }
    }

    [Fact]
    public async Task Raw_series_isolate_origins_and_entities_across_revisions()
    {
        var store = await OpenAsync();
        var boundary = await store.WriteBatchAsync([.. Golden()], Token);
        var query = new RawQuery<StreamKey>([A, A with { ProviderId = "test.two" }, A with { EntityId = "b" }],
            Start, Start.AddSeconds(8));
        var page = await store.QuerySignalsAsync(query, Token);
        Assert.Equal(boundary, page.Boundary);
        Assert.Equal(1, page.MissingSourceCount);
        var items = page.Series[0].Items;
        Assert.Equal(["ref-6", "ref-1", "ref-4", "ref-5"], items.Select(i => i.Observation.ObservationRef));
        Assert.Equal("r2", items[0].Observation.CatalogRevision);
        Assert.Equal(JsonValueKind.Null, items[0].Observation.Value!.Value.ValueKind);
        Assert.Equal(ObservationFlags.OutOfOrder, items[0].Observation.Flags);
        Assert.Equal(ObservationFlags.Duplicate, items[3].Observation.Flags);
        Assert.Equal("9007199254740993.000000000001", Assert.Single(page.Series[1].Items).Observation.Value!.Value.GetString());
        Assert.Equal("0", Assert.Single(page.Series[2].Items).Observation.Value!.Value.GetString());

        var effective = await store.QuerySignalsAsync(query with { TimeBasis = HistoryClock.Effective }, Token);
        var last = effective.Series[0].Items[^1];
        Assert.True(last.UsedReceiptFallback);
        Assert.Equal(Availability.Absent, last.Observation.Availability);
        Assert.Null(last.Observation.Value);
        var reports = await store.QueryReportsAsync(new([new("test.one", "a", "test.packet")],
            Start.AddSeconds(4), Start.AddSeconds(6), HistoryClock.Received, IncludePrevious: true), Token);
        var series = Assert.Single(reports.Series);
        Assert.Equal("ref-1", series.Previous!.Observation.ObservationRef);
        Assert.Equal(["ref-4", "ref-5"], series.Items.Select(i => i.Observation.ObservationRef));
    }

    [Fact]
    public async Task Recovery_uses_exclusive_checkpoint_and_fixed_inclusive_boundary()
    {
        var store = await OpenAsync();
        var start = await store.WriteBatchAsync([Sample(9)], Token);
        var end = await store.WriteBatchAsync([Sample(3), Sample(2)], Token);
        await store.WriteBatchAsync([Sample(1)], Token);
        var page = await store.RecoverAsync(new(start, end, 1), Token);
        Assert.True(page.HasMore);
        var first = Assert.Single(page.Items);
        Assert.Equal("ref-3", first.Occurrence.Report.ObservationRef);
        var next = await store.RecoverAsync(new(first.Position, page.Through), Token);
        Assert.False(next.HasMore);
        Assert.Equal(end, Assert.Single(next.Items).Position);
        var other = await CreateStore().GetPositionAsync(Token);
        Assert.Equal(PositionStatus.Foreign, (await store.RecoverAsync(new(other, end), Token)).Status);
        var frozen = await store.QuerySignalsAsync(new([A], Start, Start.AddSeconds(4), Boundary: end), Token);
        Assert.Equal(["ref-2", "ref-3"], frozen.Series[0].Items.Select(i => i.Observation.ObservationRef));
    }

    [Fact]
    public async Task Pending_parent_becomes_committed_then_expires_with_receipt_retention()
    {
        var store = await OpenAsync();
        Assert.Equal(ParentStatus.Unknown, (await store.LookupParentAsync("ref-1", Token)).Status);
        await store.SetPendingAsync("ref-1", true, Token);
        Assert.Equal(ParentStatus.Pending, (await store.LookupParentAsync("ref-1", Token)).Status);
        var checkpoint = await store.WriteBatchAsync([Sample(1)], Token);
        var end = await store.WriteBatchAsync([Sample(2)], Token);
        var parent = await store.LookupParentAsync("ref-1", Token);
        Assert.Equal(ParentStatus.Committed, parent.Status);
        Assert.Equal(checkpoint, parent.Item!.Position);
        var result = await store.ApplyRetentionAsync(new(Start.AddSeconds(2), 1), Token);
        Assert.Equal(1, result.Removed);
        Assert.Equal(ParentStatus.Expired, (await store.LookupParentAsync("ref-1", Token)).Status);
        Assert.Equal(PositionStatus.Expired, (await store.RecoverAsync(new(checkpoint, end), Token)).Status);
        Assert.Equal(end, await store.GetPositionAsync(Token));
        var restored = await store.ReadRestorationAsync(new(null, end), Token);
        Assert.Equal(end, Assert.Single(restored.Items).Position);
        var coverage = await store.GetCoverageAsync(new(Start, Start.AddSeconds(3)), Token);
        Assert.Equal(CoverageStatus.Partial, coverage.Status);
        Assert.Equal("retention", Assert.Single(coverage.Gaps).Reason);
    }

    [Fact]
    public async Task Continuity_requires_positive_evidence_even_for_a_silent_source()
    {
        var store = await OpenAsync();
        var interval = new ReceiptInterval(Start, Start.AddMinutes(1));
        Assert.Equal(CoverageStatus.Unknown, (await store.GetCoverageAsync(interval, Token)).Status);
        await store.RecordLifecycleAsync(new("gateway", RecorderEvent.Started, Start), Token);
        await store.RecordLifecycleAsync(new("gateway", RecorderEvent.Stopped, interval.To), Token);
        Assert.Equal(CoverageStatus.Complete, (await store.GetCoverageAsync(interval, Token)).Status);
        await store.RecordLossAsync(new(interval, "unresolved", true), Token);
        var unknown = await store.GetCoverageAsync(interval, Token);
        Assert.Equal(CoverageStatus.Unknown, unknown.Status);
        Assert.True(Assert.Single(unknown.Gaps).Uncertain);
    }

    private static CatalogManifest Catalog(string revision)
    {
        string[] origins = ["test.one", "test.two"];
        return new("1.0", revision, "test.adapter",
            [.. origins.Select(p => new SourceDescriptor(p, p, revision, []))],
            [new("test.one", "a", "A"), new("test.one", "b", "B"), new("test.two", "a", "A")],
            [.. origins.Select(p => new ReportDescriptor(p, "test.packet", "Packet", "test.schema", 1, true, null, [], []))],
            [.. origins.Select(p => new SignalDescriptor(p, "test.number", "test.packet", "/n",
                p == "test.two" ? LogicalValueType.Decimal : LogicalValueType.UInt64,
                "Count", null, null, null, null, null, null, [], []))],
            [new("test.schema", 1, JsonElement.Parse("""{"type":"object","properties":{"n":{"type":["string","null"]}}}"""))]);
    }

    private async Task<IHistoryStore> OpenAsync()
    {
        var store = CreateStore();
        await store.SaveCatalogAsync(Catalog("r1"), Token);
        await store.SaveCatalogAsync(Catalog("r2"), Token);
        return store;
    }

    [Fact]
    public async Task Catalog_revisions_are_immutable_and_resolve_original_schemas()
    {
        var store = await OpenAsync();
        await store.WriteBatchAsync([.. Golden()], Token);
        await store.SaveCatalogAsync(Catalog("r1"), Token);
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            store.SaveCatalogAsync(Catalog("r1") with { AdapterInstanceId = "another.adapter" }, Token));
        var original = await store.GetCatalogAsync("r1", Token);
        Assert.Equal("test.adapter", original!.AdapterInstanceId);
        Assert.Equal("object", Assert.Single(original.Schemas!).Schema.GetProperty("type").GetString());
        Assert.Equal("r2", (await store.GetCatalogAsync("r2", Token))!.Revision);
    }

    [Fact]
    public async Task Duplicate_reference_rejects_whole_batch()
    {
        var store = await OpenAsync();
        var previous = await store.WriteBatchAsync([Sample(1)], Token);
        await Assert.ThrowsAsync<ArgumentException>(() => store.WriteBatchAsync([Sample(2), Sample(1)], Token));
        Assert.Equal(previous, await store.GetPositionAsync(Token));
        Assert.Equal(ParentStatus.Unknown, (await store.LookupParentAsync("ref-2", Token)).Status);
    }

    [Fact]
    public async Task Quality_filters_apply_before_the_global_limit()
    {
        var store = await OpenAsync();
        await store.WriteBatchAsync([.. Golden()], Token);
        var query = new RawQuery<StreamKey>([A, A with { ProviderId = "test.two" }], Start, Start.AddSeconds(8),
            HistoryClock.Effective, QualityPolicy: QualityPolicy.ValidMeasurements, Limit: 2);
        var page = await store.QuerySignalsAsync(query, Token);
        Assert.True(page.Truncated);
        Assert.Equal("ref-1", Assert.Single(page.Series[0].Items).Observation.ObservationRef);
        Assert.Equal("ref-2", Assert.Single(page.Series[1].Items).Observation.ObservationRef);
        var filtered = await store.QuerySignalsAsync(query with { Limit = 10 }, Token);
        Assert.False(filtered.Truncated);
        Assert.Equal(["ref-1", "ref-4"], filtered.Series[0].Items.Select(i => i.Observation.ObservationRef));
        var late = await store.QuerySignalsAsync(query with
        {
            QualityPolicy = QualityPolicy.ExcludeDuplicates,
            Required = ObservationFlags.OutOfOrder,
        }, Token);
        Assert.Equal("ref-6", Assert.Single(late.Series[0].Items).Observation.ObservationRef);
    }

    [Fact]
    public async Task Unsupported_queries_fail_before_reading_an_empty_store()
    {
        var store = CreateStore();
        var query = new RawQuery<StreamKey>([A], Start, Start.AddSeconds(1));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>("Mode", () => store.QuerySignalsAsync(query with { Mode = (HistoryMode)1 }, Token));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>("Limit", () => store.QuerySignalsAsync(query with { Limit = 10_001 }, Token));
        await Assert.ThrowsAsync<ArgumentException>("Required", () => store.QuerySignalsAsync(query with { Required = (ObservationFlags)16 }, Token));
        await Assert.ThrowsAsync<ArgumentException>("Streams", () => store.QuerySignalsAsync(query with { Streams = [] }, Token));
        await Assert.ThrowsAsync<ArgumentException>("From", () => store.QuerySignalsAsync(query with { From = Start.ToOffset(TimeSpan.FromHours(1)) }, Token));
    }

    [Fact]
    public async Task Late_non_null_measurement_is_retained_but_ineligible()
    {
        var store = await OpenAsync();
        var late = Occurrence(Sample(2).Report with { SourceTimestamp = Start, Flags = ObservationFlags.OutOfOrder });
        await store.WriteBatchAsync([Sample(1), late], Token);
        var query = new RawQuery<StreamKey>([A], Start, Start.AddSeconds(3), QualityPolicy: QualityPolicy.ValidMeasurements);
        Assert.Equal("ref-1", Assert.Single((await store.QuerySignalsAsync(query, Token)).Series[0].Items).Observation.ObservationRef);
        var parent = (await store.LookupParentAsync("ref-2", Token)).Item!.Occurrence.Report;
        Assert.Equal(ObservationFlags.OutOfOrder, parent.Flags);
    }

    [Fact]
    public async Task Retention_of_last_row_expires_old_position_without_reuse()
    {
        var store = await OpenAsync();
        await store.SaveCatalogAsync(Catalog("r1"), Token);
        var original = await store.WriteBatchAsync([Sample(1)], Token);
        await store.ApplyRetentionAsync(new(Start.AddSeconds(2)), Token);
        var current = await store.GetPositionAsync(Token);
        Assert.Equal(PositionStatus.Expired, (await store.RecoverAsync(new(original, current), Token)).Status);
        Assert.Equal(PositionStatus.Available, (await store.RecoverAsync(new(null, current), Token)).Status);
        var next = await store.WriteBatchAsync([Sample(2)], Token);
        Assert.NotEqual(original, next);
    }

    [Fact]
    public async Task Unresolvable_catalog_revision_cannot_leave_orphan_rows()
    {
        var store = await OpenAsync();
        var previous = await store.GetPositionAsync(Token);
        var unknown = Occurrence(Sample(2).Report with { CatalogRevision = "missing" });
        await Assert.ThrowsAsync<InvalidOperationException>(() => store.WriteBatchAsync([Sample(1), unknown], Token));
        Assert.Equal(previous, await store.GetPositionAsync(Token));
    }

    [Fact]
    public async Task Default_page_caps_combined_series_at_ten_thousand()
    {
        var store = await OpenAsync();
        var second = A with { EntityId = "b" };
        await store.WriteBatchAsync([.. Enumerable.Range(1, 10_000).Select(i =>
            i % 2 == 0 ? Sample(i) : Occurrence(Sample(i).Report with { EntityId = "b" }))], Token);
        await store.WriteBatchAsync([Sample(10_001)], Token);
        var page = await store.QuerySignalsAsync(new([A, second], Start, Start.AddDays(1)), Token);
        Assert.True(page.Truncated);
        Assert.Equal(5000, page.Series[0].Items.Length);
        Assert.Equal(5000, page.Series[1].Items.Length);
        Assert.Equal("ref-10000", page.Series[0].Items[^1].Observation.ObservationRef);
    }

    [Fact]
    public async Task Recovery_preserves_original_context_across_gateway_restart()
    {
        var store = await OpenAsync();
        var through = await store.WriteBatchAsync([.. Golden()], Token);
        var rows = (await store.RecoverAsync(new(null, through), Token)).Items;
        Assert.Equal(7, rows.Length);
        var occurrence = rows[5].Occurrence;
        Assert.Equal("restart", occurrence.Report.GatewaySessionId);
        Assert.Equal("run", occurrence.Report.SourceSessionId);
        Assert.Equal(1, occurrence.Report.IngestionSequence);
        Assert.Equal(1, occurrence.Report.SchemaVersion);
        Assert.Equal("r2", occurrence.Report.CatalogRevision);
        Assert.Equal("ref-6", occurrence.Report.ObservationRef);
        Assert.Equal(Start.AddSeconds(6), occurrence.Report.ReceivedTimestamp);
        Assert.Equal(Start.AddSeconds(1), occurrence.Report.SourceTimestamp);
        Assert.Equal(JsonValueKind.Null, occurrence.Report.Data.GetProperty("n").ValueKind);
        Assert.Equal("ref-6", Assert.Single(occurrence.Signals).ObservationRef);
        Assert.Null(rows[6].Occurrence.Report.SourceTimestamp);
        Assert.False(rows[6].Occurrence.Report.Data.TryGetProperty("n", out _));
    }
}
