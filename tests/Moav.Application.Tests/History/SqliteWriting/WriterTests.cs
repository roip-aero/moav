using System.Text.Json;
using Moav.Application.History.Contracts;
using Moav.Application.History.Models;
using Moav.Application.Tests.History.Contracts;
using Moav.Contracts.Catalog;
using Moav.Contracts.Observations;
using Moav.Contracts.Quality;
using Moav.Infrastructure.Sqlite;

namespace Moav.Application.Tests.History.SqliteWriting;

public sealed class SqliteHistoryContractTests : HistoryContract, IDisposable
{
    private readonly DirectoryInfo directory = Directory.CreateTempSubdirectory();
    private readonly List<SqliteHistoryStore> stores = [];

    protected override IHistoryStore CreateStore()
    {
        var store = new SqliteHistoryStore(Path.Combine(directory.FullName, Path.GetRandomFileName()));
        stores.Add(store);
        return store;
    }

    public void Dispose()
    {
        foreach (var store in stores)
        {
            store.Dispose();
        }
        directory.Delete(true);
    }
}

public sealed class WriterTests : IDisposable
{
    private readonly DirectoryInfo directory = Directory.CreateTempSubdirectory();
    private string FileName => Path.Combine(directory.FullName, "writer.db");
    private static CancellationToken Token => TestContext.Current.CancellationToken;
    public void Dispose() => directory.Delete(true);

    private static readonly string[] Names = ["x", "y"];
    private static CatalogManifest Catalog => new("1.0", "rev", "test.adapter", [new("lab", "Lab", "rev", [])], [],
        [new("lab", "packet", "Packet", "schema", 1, false, null, [], [])],
        [.. Names.Select(id => new SignalDescriptor("lab",id,"packet","/"+id,LogicalValueType.UInt64,
            id,null,null,null,null,null,null,[],[]))],
        [new("schema", 1, JsonElement.Parse("""{"type":"object"}"""))]);

    private static AcceptedOccurrence Row(string id, long sequence)
    {
        var time = DateTimeOffset.UnixEpoch.AddTicks(sequence);
        var report = new ReportObservation("lab", null, "packet", "rev", 1, null, "same", id, sequence, id, null, time,
            JsonElement.Parse("""{"x":"18446744073709551615","y":null}"""), Validity.Valid, ObservationFlags.SourceTimeUnavailable);
        return new(report, report.Data.EnumerateObject().Select(p => new SignalObservation("lab", null, p.Name, "packet", id,
            "rev", id, sequence, null, time, time, p.Value, p.Name == "x" ? Availability.Present : Availability.Null, report.Validity, report.Flags)));
    }

    [Fact]
    public async Task Incomplete_children_and_changed_retries_cannot_advance_the_boundary()
    {
        using var store = new SqliteHistoryStore(FileName);
        await store.SaveCatalogAsync(Catalog, Token);
        var first = Row("first", 1);
        var second = Row("second", 2);
        var committed = await store.WriteBatchAsync([first], Token);
        await Assert.ThrowsAsync<ArgumentException>(() => store.WriteBatchAsync([Row("first", 3)], Token));
        await Assert.ThrowsAsync<ArgumentException>(() => store.WriteBatchAsync([new(second.Report, [second.Signals[0]])], Token));
        Assert.Equal(committed, await store.GetPositionAsync(Token));
        var latest = await store.WriteBatchAsync([second], Token);
        Assert.Equal(committed, await store.WriteBatchAsync([first], Token));
        Assert.Equal(latest, await store.GetPositionAsync(Token));
    }

    [Theory]
    [InlineData("Parent")]
    [InlineData("Child")]
    [InlineData("Boundary")]
    public async Task Failure_hides_entire_batch_and_allows_retry(string stage)
    {
        using var reader = new SqliteHistoryStore(FileName);
        await reader.SaveCatalogAsync(Catalog, Token);
        var before = await reader.WriteBatchAsync([Row("first", 9)], Token);
        using var writer = new SqliteHistoryStore(FileName)
        {
            OnWriting = point =>
            {
                if (point.ToString() == stage)
                {
                    using var db = reader.OpenReader();
                    using var command = db.CreateCommand();
                    command.CommandText = "SELECT (SELECT count(*) FROM reports), (SELECT count(*) FROM signals), high FROM storage";
                    using var row = command.ExecuteReader();
                    Assert.True(row.Read());
                    Assert.Equal((1, 2, 1), (row.GetInt32(0), row.GetInt32(1), row.GetInt32(2)));
                    throw new IOException();
                }
            }
        };
        var a = Row("a", 1);
        var b = Row("b", 2);
        await Assert.ThrowsAsync<IOException>(() => writer.WriteBatchAsync([a, b], Token));
        using var reopened = new SqliteHistoryStore(FileName);
        Assert.Equal(before, await reopened.GetPositionAsync(Token));
        Assert.Equal(ParentStatus.Unknown, (await reopened.LookupParentAsync("a", Token)).Status);
        var after = await reopened.WriteBatchAsync([a, b], Token);
        using var restart = new SqliteHistoryStore(FileName);
        Assert.Equal(after, await restart.WriteBatchAsync([Row("a", 1), Row("b", 2)], Token));
        Assert.Equal(after, await reader.GetPositionAsync(Token));
        var rows = (await restart.RecoverAsync(new(before, after), Token)).Items;
        Assert.Equal(["a", "b"], rows.Select(r => r.Occurrence.Report.ObservationRef));
        Assert.All(rows, r =>
        {
            Assert.Null(r.Occurrence.Report.EntityId);
            Assert.Equal(2, r.Occurrence.Signals.Length);
            Assert.Equal(JsonValueKind.Null, r.Occurrence.Signals[1].Value!.Value.ValueKind);
        });
    }
}

