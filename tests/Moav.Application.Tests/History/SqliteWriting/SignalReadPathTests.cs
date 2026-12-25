using System.Text.Json;
using Microsoft.Data.Sqlite;
using Moav.Application.History.Models;
using Moav.Contracts.Catalog;
using Moav.Contracts.Identity;
using Moav.Contracts.Observations;
using Moav.Contracts.Quality;
using Moav.Infrastructure.Sqlite;

namespace Moav.Application.Tests.History.SqliteWriting;

/// <summary>Signals have no index of their own stream; they are read through the report stream that carries them.</summary>
public sealed class SignalReadPathTests : IDisposable
{
    private readonly DirectoryInfo directory = Directory.CreateTempSubdirectory();
    private string FileName => Path.Combine(directory.FullName, "history.db");
    private static CancellationToken Token => TestContext.Current.CancellationToken;
    private static DateTimeOffset At(int second) => DateTimeOffset.UnixEpoch.AddSeconds(second);
    private static readonly StreamKey Level = new("lab.one", null, "lab.level");
    public void Dispose() => directory.Delete(true);

    private static CatalogManifest Catalog(string revision, string report) => new("1.0", revision, "lab.adapter",
        [new("lab.one", "Lab", revision, [])], [],
        [new("lab.one", report, "Packet", "schema", 1, false, null, [], [])],
        [new("lab.one", "lab.level", report, "/n", LogicalValueType.UInt64, "Level", null, null, null, null, null, null, [], [])],
        [new("schema", 1, JsonElement.Parse("""{"type":"object"}"""))]);

    private static AcceptedOccurrence Row(int number, int? source, int? ownSource, string revision = "r1", string report = "lab.first")
    {
        DateTimeOffset? time = source is { } s ? At(s) : null;
        DateTimeOffset? signalTime = ownSource is { } own ? At(own) : null;
        var parent = new ReportObservation("lab.one", null, report, revision, 1, null, null, "gw", number, $"row-{number}",
            time, At(number), JsonElement.Parse("""{"n":"1"}"""), Validity.Valid, ObservationFlags.None);
        return new(parent, [new SignalObservation("lab.one", null, "lab.level", report, parent.ObservationRef, revision, "gw", number,
            signalTime, At(number), signalTime ?? At(number), parent.Data.GetProperty("n"), Availability.Present,
            Validity.Valid, ObservationFlags.None)]);
    }

    private async Task<SqliteHistoryStore> Store()
    {
        var store = new SqliteHistoryStore(FileName);
        await store.SaveCatalogAsync(Catalog("r1", "lab.first"), Token);
        return store;
    }

    private static async Task<string[]> Refs(SqliteHistoryStore store, HistoryClock clock, int limit = 100)
    {
        var page = await store.QuerySignalsAsync(new([Level], At(0), At(1000), clock) { Limit = limit }, Token);
        var refs = page.Series.Single().Items.Select(i => i.Observation.ObservationRef).ToList();
        if (page.Next is { } next)
        {
            var rest = await store.QuerySignalsAsync(
                new([Level], At(0), At(1000), clock) { Limit = 100, Boundary = page.Boundary, After = next }, Token);
            refs.AddRange(rest.Series.Single().Items.Select(i => i.Observation.ObservationRef));
        }
        return [.. refs];
    }

    [Fact]
    public async Task Signals_with_their_own_source_time_are_ordered_and_filtered_by_it()
    {
        using var store = await Store();
        // Reports 1 and 2 are first aligned with their signals; 3 to 5 are not.
        await store.WriteBatchAsync([Row(1, 10, 10), Row(2, 20, 20)], Token);
        Assert.Equal(["row-1", "row-2"], await Refs(store, HistoryClock.Source));
        await store.WriteBatchAsync([Row(3, 30, 5), Row(4, null, 15), Row(5, 40, null)], Token);

        Assert.Equal(["row-3", "row-1", "row-4", "row-2"], await Refs(store, HistoryClock.Source, limit: 2));
        Assert.Equal(["row-3", "row-5", "row-1", "row-4", "row-2"], await Refs(store, HistoryClock.Effective, limit: 2));
        Assert.Equal(["row-1", "row-2", "row-3", "row-4", "row-5"], await Refs(store, HistoryClock.Received, limit: 2));
        var bySource = await store.QuerySignalsAsync(new([Level], At(0), At(1000), HistoryClock.Source), Token);
        Assert.Equal(1, bySource.MissingSourceCount);
    }

    [Theory]
    [InlineData(HistoryClock.Source)]
    [InlineData(HistoryClock.Received)]
    public async Task A_signal_carried_by_another_report_after_a_catalog_change_stays_one_series(HistoryClock clock)
    {
        using var store = await Store();
        await store.WriteBatchAsync([Row(1, 1, 1), Row(3, 3, 3)], Token);
        await store.SaveCatalogAsync(Catalog("r2", "lab.second"), Token);
        await store.WriteBatchAsync([Row(2, 2, 2, "r2", "lab.second"), Row(4, 4, 4, "r2", "lab.second")], Token);

        // Receipt times are the row numbers, so both clocks give one order.
        Assert.Equal(["row-1", "row-2", "row-3", "row-4"], await Refs(store, clock, limit: 3));
    }

    [Fact]
    public async Task Appending_keeps_no_index_ordered_by_signal_stream()
    {
        using var store = await Store();
        using var db = store.OpenReader();
        using var command = db.CreateCommand();
        command.CommandText = """
            SELECT group_concat(c.name,',') FROM pragma_index_list('signals') i, pragma_index_info(i.name) c
            GROUP BY i.name ORDER BY 1
            """;
        var indexes = new List<string>();
        using var rows = command.ExecuteReader();
        while (rows.Read())
        {
            indexes.Add(rows.GetString(0));
        }

        // Every index must grow at the end: position first.
        Assert.All(indexes, columns => Assert.StartsWith("position,", columns, StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_version_two_database_is_upgraded_and_keeps_its_signal_history()
    {
        using (var store = await Store())
        {
            await store.WriteBatchAsync([Row(1, 10, 10), Row(2, 20, 5)], Token);
        }
        using (var db = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = FileName, Pooling = false }.ToString()))
        {
            db.Open();
            using var command = db.CreateCommand();
            command.CommandText = """
                DROP TABLE streams;
                CREATE INDEX signal_source ON signals(provider,entity,signal,source,position) WHERE source IS NOT NULL;
                CREATE INDEX signal_received ON signals(provider,entity,signal,received,position);
                PRAGMA user_version=2;
                """;
            command.ExecuteNonQuery();
        }

        using var upgraded = new SqliteHistoryStore(FileName);
        Assert.Equal(["row-2", "row-1"], await Refs(upgraded, HistoryClock.Source));
        Assert.Equal(["row-1", "row-2"], await Refs(upgraded, HistoryClock.Received));
    }
}
