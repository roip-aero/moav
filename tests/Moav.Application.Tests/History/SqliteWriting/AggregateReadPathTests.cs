using System.Text.Json;
using Moav.Application.History.Contracts;
using Moav.Application.History.Models;
using Moav.Application.History.Queries;
using Moav.Application.Tests.History.InMemory;
using Moav.Contracts.Catalog;
using Moav.Contracts.Identity;
using Moav.Contracts.Observations;
using Moav.Contracts.Quality;
using Moav.Contracts.Subscriptions;
using Moav.Infrastructure.Sqlite;

namespace Moav.Application.Tests.History.SqliteWriting;

/// <summary>
/// Aggregates consume many streams page by page. Every page size must give the rows, and therefore the buckets, of the
/// in-memory reference.
/// </summary>
public sealed class AggregateReadPathTests : IDisposable
{
    private readonly DirectoryInfo directory = Directory.CreateTempSubdirectory();
    private static CancellationToken Token => TestContext.Current.CancellationToken;
    private static DateTimeOffset At(int second) => DateTimeOffset.UnixEpoch.AddSeconds(second);
    public void Dispose() => directory.Delete(true);

    private static readonly string[] Names = ["lab.a", "lab.b", "lab.c"];
    private static readonly StreamKey[] Keys =
    [
        new("lab.one", null, "lab.c"), new("lab.one", null, "lab.a"), new("lab.one", null, "lab.other"),
        new("lab.one", null, "lab.b"), new("lab.one", null, "lab.never"),
    ];

    private static SignalDescriptor Descriptor(string id, string report) =>
        new("lab.one", id, report, "/" + id, LogicalValueType.Int64, id, null, null, null, null, null, null, [], []);

    private static string[] Descriptors(params string[] ids) => ids;

    private static CatalogManifest Catalog() => new("1.0", "r1", "lab.adapter",
        [new("lab.one", "Lab", "r1", [])], [],
        [
            new("lab.one", "lab.packet", "Packet", "schema", 1, false, null, [], []),
            new("lab.one", "lab.side", "Side", "schema", 1, false, null, [], []),
        ],
        [.. Names.Select(n => Descriptor(n, "lab.packet")), Descriptor("lab.other", "lab.side")],
        [new("schema", 1, JsonElement.Parse("""{"type":"object"}"""))]);

    // Three reports share each receipt tick, so pages split ties. Nothing is received in [40,70).
    private static AcceptedOccurrence Row(int number)
    {
        var second = number / 3;
        var received = At(second < 40 ? second : second + 30);
        var side = number % 7 == 0;
        var flags = (number % 11) switch
        {
            0 => ObservationFlags.Duplicate,
            1 => ObservationFlags.OutOfOrder,
            2 => ObservationFlags.OutsideExpectedRange,
            _ => ObservationFlags.None,
        };
        DateTimeOffset? source = number % 5 == 0 ? null : received.AddSeconds(-(number % 4));
        var report = new ReportObservation("lab.one", null, side ? "lab.side" : "lab.packet", "r1", 1, null, null, "gw", number,
            $"row-{number}", source, received, JsonElement.Parse("{}"), Validity.Valid, flags);
        string[] ids = side ? ["lab.other"] : Names;
        return new(report, ids.Select((id, i) =>
        {
            var availability = ((number + i) % 13) switch
            {
                0 => Availability.Null,
                1 => Availability.Absent,
                _ => Availability.Present,
            };
            JsonElement? value = availability switch
            {
                Availability.Present => JsonSerializer.SerializeToElement(((number * 31 + i) % 101).ToString(System.Globalization.CultureInfo.InvariantCulture)),
                Availability.Null => JsonElement.Parse("null"),
                _ => null,
            };
            // Some signals carry a source time of their own.
            var own = id == "lab.b" && number % 4 == 0 ? received.AddSeconds(-7) : source;
            return new SignalObservation("lab.one", null, id, report.ReportId, report.ObservationRef, "r1", "gw", number,
                own, received, own ?? received, value, availability, Validity.Valid, flags);
        }));
    }

    private static async Task<IHistoryStore> Fill(IHistoryStore store)
    {
        await store.SaveCatalogAsync(Catalog(), Token);
        await store.WriteBatchAsync([.. Enumerable.Range(1, 150).Select(Row)], Token);
        return store;
    }

    /// <summary>Reads every page the way the aggregate endpoint does, appending between pages.</summary>
    private static async Task<string> Consume(IHistoryStore store, RawQuery<StreamKey> query, bool append)
    {
        var from = query.From;
        var to = query.To;
        var width = TimeSpan.FromSeconds(4).Ticks;
        var count = (int)(1 + ((to - from).Ticks - 1) / width);
        var series = Keys.Select(k => new SignalAggregate(new(k.ProviderId, k.EntityId, k.Id), from, to, width, count)).ToArray();
        var rows = Keys.Select(_ => new List<string>()).ToArray();
        var summary = new List<string>();
        var later = 1000;
        do
        {
            var page = await store.QuerySignalsAsync(query with { CountMatches = query.After is null }, Token);
            Assert.Equal(PositionStatus.Available, page.Status);
            if (query.After is null)
            {
                summary.Add($"matching={page.MatchingRows} missing={page.MissingSourceCount}");
            }
            for (var i = 0; i < Keys.Length; i++)
            {
                var part = page.Series[i];
                Assert.Equal(Keys[i], part.Stream);
                var descriptor = Descriptor(Keys[i].Id, "lab.packet");
                foreach (var row in part.Items.Prepend(part.Previous))
                {
                    if (row is null)
                    {
                        continue;
                    }
                    var previous = ReferenceEquals(row, part.Previous);
                    var o = row.Observation;
                    rows[i].Add($"{previous} {o.ObservationRef} {o.SignalId} {row.Timestamp:O} {row.UsedReceiptFallback} " +
                        $"{o.Availability} {o.Flags} {o.Value?.GetRawText()} {o.SourceTimestamp:O} {o.ReceivedTimestamp:O}");
                    Assert.True(series[i].Accepts(descriptor));
                    series[i].Add(row, descriptor, previous, Token);
                }
            }
            query = query with { Boundary = page.Boundary, After = page.Next };
            // Rows above the pinned boundary must stay invisible to later pages.
            if (append && query.After != null && later < 1003)
            {
                await store.WriteBatchAsync([Row(later++)], Token);
            }
        }
        while (query.After != null);

        for (var i = 0; i < Keys.Length; i++)
        {
            summary.Add(Keys[i].Id);
            summary.AddRange(rows[i]);
            summary.AddRange(series[i].Finish(Token).Buckets!.Select(b =>
                $"{b.From:O} {b.To:O} {b.TotalCount} {b.ValidCount} {b.QualityCounts} {b.Average} {b.First?.Observation.ObservationRef} " +
                $"{b.Last?.Observation.ObservationRef} {b.Minimum?.Observation.ObservationRef} {b.Maximum?.Observation.ObservationRef}"));
        }
        return string.Join('\n', summary);
    }

    [Fact]
    public async Task Readers_kept_while_recording_see_new_commits_and_close_when_it_stops()
    {
        var path = Path.Combine(directory.FullName, "readers.db");
        using var store = new SqliteHistoryStore(path);
        await store.SaveCatalogAsync(Catalog(), Token);
        await store.RecordLifecycleAsync(new("gw", RecorderEvent.Started, At(0)), Token);
        var query = new RawQuery<StreamKey>([.. Keys], At(0), At(95), HistoryClock.Received);
        await store.WriteBatchAsync([Row(1)], Token);
        Assert.Equal(3, (await store.QuerySignalsAsync(query, Token)).Series.Sum(s => s.Items.Length));
        await store.WriteBatchAsync([Row(2)], Token);
        Assert.Equal(6, (await store.QuerySignalsAsync(query, Token)).Series.Sum(s => s.Items.Length));

        await store.RecordLifecycleAsync(new("gw", RecorderEvent.Stopped, At(90)), Token);
        // Windows refuses to delete a database that is still open.
        File.Delete(path);
        Assert.False(File.Exists(path));
    }

    [Fact]
    public async Task A_moved_signal_and_flag_filters_read_like_the_reference()
    {
        // After the move lab.a is carried by two reports, so its group cannot share one index walk.
        static async Task<IHistoryStore> Moved(IHistoryStore store)
        {
            await Fill(store);
            var catalog = Catalog();
            await store.SaveCatalogAsync(catalog with
            {
                Revision = "r2",
                Signals = [.. catalog.Signals.Select(s => s.Id == "lab.a" ? s with { ReportId = "lab.side" } : s)],
            }, Token);
            var at = At(75);
            var report = new ReportObservation("lab.one", null, "lab.side", "r2", 1, null, null, "gw", 500, "moved", at, at,
                JsonElement.Parse("{}"), Validity.Valid, ObservationFlags.None);
            await store.WriteBatchAsync([new(report, Descriptors("lab.a", "lab.other").Select(id => new SignalObservation("lab.one", null, id,
                "lab.side", "moved", "r2", "gw", 500, at, at, at, JsonElement.Parse("\"7\""), Availability.Present, Validity.Valid,
                ObservationFlags.None)))], Token);
            return store;
        }

        var all = new RawQuery<StreamKey>([.. Keys], At(5), At(95), HistoryClock.Received);
        var number = 0;
        foreach (var query in new[]
        {
            all,
            all with { Required = ObservationFlags.OutsideExpectedRange },
            all with { Excluded = ObservationFlags.OutsideExpectedRange },
        })
        {
            foreach (var moved in new[] { false, true })
            {
                var expected = await Consume(moved ? await Moved(new MemoryHistory()) : await Fill(new MemoryHistory()), query, append: false);
                using var store = new SqliteHistoryStore(Path.Combine(directory.FullName, $"moved-{number++}.db"));
                var actual = await Consume(moved ? await Moved(store) : await Fill(store), query with { Limit = 7 }, append: false);
                Assert.Equal(expected, actual);
            }
        }
    }

    [Theory]
    [InlineData(HistoryClock.Received, false)]
    [InlineData(HistoryClock.Received, true)]
    [InlineData(HistoryClock.Source, false)]
    [InlineData(HistoryClock.Source, true)]
    [InlineData(HistoryClock.Effective, false)]
    public async Task Every_page_size_reads_the_rows_and_buckets_of_the_reference(HistoryClock clock, bool previous)
    {
        foreach (var policy in Enum.GetValues<QualityPolicy>())
        {
            var reference = new RawQuery<StreamKey>([.. Keys], At(5), At(95), clock, QualityPolicy: policy, IncludePrevious: previous);
            var expected = await Consume(await Fill(new MemoryHistory()), reference, append: false);
            foreach (var limit in new[] { 6, 7, 8, 64, 10_000 })
            {
                using var store = new SqliteHistoryStore(Path.Combine(directory.FullName, $"{policy}-{limit}.db"));
                var actual = await Consume(await Fill(store), reference with { Limit = limit }, append: true);
                Assert.Equal(expected, actual);
            }
        }
    }
}
