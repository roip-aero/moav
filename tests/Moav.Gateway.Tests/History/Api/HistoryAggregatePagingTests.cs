using System.Globalization;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;
using Moav.Application.History.Contracts;
using Moav.Application.History.Models;
using Moav.Contracts.Catalog;
using Moav.Contracts.Observations;
using Moav.Contracts.Quality;

namespace Moav.Gateway.Tests.History.Api;

/// <summary>Signals sharing a report, aggregated across many pages, with empty buckets and incomplete coverage.</summary>
public sealed class HistoryAggregatePagingTests
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;
    private static DateTimeOffset At(int second) => DateTimeOffset.UnixEpoch.AddSeconds(second);
    private static readonly string[] Signals = ["test.n", "test.m"];
    private static readonly int[] Received = [1, 2, 3, 4, 9, 10, 11, 12];
    private static readonly int[] Totals = [4, 0, 4];

    private static CatalogManifest Catalog() => new("1.0", "r1", "test.adapter",
        [new("test.one", "Test", "r1", [])], [new("test.one", "a", "A")],
        [new("test.one", "test.packet", "Packet", "schema", 1, true, null, [], [])],
        [.. Signals.Select(id => new SignalDescriptor("test.one", id, "test.packet", "/" + id, LogicalValueType.Int64, id,
            null, null, null, null, null, null, [], []))],
        [new("schema", 1, JsonElement.Parse("""{"type":"object"}"""))]);

    private static AcceptedOccurrence Row(int second)
    {
        var at = At(second);
        var report = new ReportObservation("test.one", "a", "test.packet", "r1", 1, null, null, "gw", second, $"ref-{second}",
            at, at, JsonElement.Parse("{}"), Validity.Valid, ObservationFlags.None);
        return new(report, Signals.Select((id, i) => new SignalObservation("test.one", "a", id, "test.packet", report.ObservationRef,
            "r1", "gw", second, at, at, at, JsonSerializer.SerializeToElement((i == 0 ? second : second * 10).ToString(CultureInfo.InvariantCulture)),
            Availability.Present, Validity.Valid, ObservationFlags.None)));
    }

    [Theory]
    [InlineData(null, "unknown")]
    [InlineData(false, "partial")]
    [InlineData(true, "unknown")]
    public async Task PagedBucketsKeepEmptyIntervalsGapsAndUnknownCoverage(bool? uncertain, string continuity)
    {
        var directory = Directory.CreateTempSubdirectory();
        try
        {
            await using var host = new ScriptedGatewayFactory(new(Fixtures.Catalog()), new()
            {
                ["History:Path"] = Path.Combine(directory.FullName, "paging.sqlite"),
                ["History:Enabled"] = "true",
                ["History:FlushIntervalMs"] = "60000",
            })
            { Clock = new FakeTimeProvider(At(20)) };
            await host.WaitUntilReadyAsync();
            var store = host.Services.GetRequiredService<IHistoryStore>();
            await store.SaveCatalogAsync(Catalog(), Token);
            // Nothing is received in the second bucket.
            await store.WriteBatchAsync([.. Received.Select(Row)], Token);
            if (uncertain is { } unsure)
            {
                await store.RecordLossAsync(new(new(At(5), At(9)), "overflow", unsure, unsure ? null : 4, "test.one"), Token);
            }

            using var client = host.CreateClient();
            async Task<JsonNode> Query(int limit)
            {
                using var response = await client.PostAsJsonAsync(new Uri("/api/v1/history/signals/query", UriKind.Relative), new
                {
                    streams = Signals.Select(id => new { providerId = "test.one", entityId = "a", signalId = id }),
                    from = At(1),
                    to = At(13),
                    timeBasis = "received",
                    mode = "numericBuckets",
                    bucketWidthMs = 4000,
                    limit,
                }, Token);
                response.EnsureSuccessStatusCode();
                return (await response.Content.ReadFromJsonAsync<JsonNode>(Token))!;
            }

            // Six is the smallest limit holding the buckets: sixteen rows then take three pages.
            var paged = await Query(6);
            Assert.True(JsonNode.DeepEquals(await Query(10_000), paged));
            var coverage = paged["metadata"]!["receiptCoverage"]!;
            Assert.Equal(continuity, coverage["status"]!.GetValue<string>());
            Assert.Equal(uncertain is null ? 0 : 1, coverage["gaps"]!.AsArray().Count);
            foreach (var (series, scale) in new[] { (0, 1), (1, 10) })
            {
                var buckets = paged["items"]![series]!["buckets"]!.AsArray();
                Assert.Equal(Totals, buckets.Select(b => b!["totalCount"]!.GetValue<int>()));
                Assert.Null(buckets[1]!["average"]);
                Assert.Null(buckets[1]!["first"]);
                Assert.Equal((2.5m * scale).ToString("0.#", CultureInfo.InvariantCulture), buckets[0]!["average"]!.GetValue<string>());
                Assert.Equal((10.5m * scale).ToString("0.#", CultureInfo.InvariantCulture), buckets[2]!["average"]!.GetValue<string>());
                Assert.Equal("ref-9", buckets[2]!["minimum"]!["observation"]!["observationRef"]!.GetValue<string>());
                Assert.Equal("ref-12", buckets[2]!["maximum"]!["observation"]!["observationRef"]!.GetValue<string>());
            }
        }
        finally
        {
            directory.Delete(true);
        }
    }

    // Ten minutes is long enough to be kept in memory between queries.
    [Fact]
    public async Task RepeatedLongScansKeepBucketsGapsAndUnknownCoverageAsStorageChanges()
    {
        var directory = Directory.CreateTempSubdirectory();
        try
        {
            await using var host = new ScriptedGatewayFactory(new(Fixtures.Catalog()), new()
            {
                ["History:Path"] = Path.Combine(directory.FullName, "repeated.sqlite"),
                ["History:Enabled"] = "true",
                ["History:FlushIntervalMs"] = "60000",
            })
            { Clock = new FakeTimeProvider(At(20)) };
            await host.WaitUntilReadyAsync();
            var store = host.Services.GetRequiredService<IHistoryStore>();
            await store.SaveCatalogAsync(Catalog(), Token);
            await store.WriteBatchAsync([.. Received.Select(Row)], Token);
            await store.RecordLossAsync(new(new(At(5), At(9)), "overflow", true, null, "test.one"), Token);

            using var client = host.CreateClient();
            async Task<JsonNode> Query()
            {
                using var response = await client.PostAsJsonAsync(new Uri("/api/v1/history/signals/query", UriKind.Relative), new
                {
                    streams = Signals.Select(id => new { providerId = "test.one", entityId = "a", signalId = id }),
                    from = At(1),
                    to = At(601),
                    timeBasis = "received",
                    mode = "numericBuckets",
                    bucketWidthMs = 4000,
                    limit = 10_000,
                }, Token);
                response.EnsureSuccessStatusCode();
                return (await response.Content.ReadFromJsonAsync<JsonNode>(Token))!;
            }
            static int[] Counts(JsonNode result) =>
                [.. result["items"]![0]!["buckets"]!.AsArray().Take(4).Select(b => b!["totalCount"]!.GetValue<int>())];

            var cold = await Query();
            var warm = await Query();
            Assert.True(JsonNode.DeepEquals(cold, warm));
            Assert.Equal([4, 0, 4, 0], Counts(warm));
            Assert.Equal("unknown", warm["metadata"]!["receiptCoverage"]!["status"]!.GetValue<string>());
            Assert.Single(warm["metadata"]!["receiptCoverage"]!["gaps"]!.AsArray());

            await store.WriteBatchAsync([Row(14)], Token);
            var appended = await Query();
            Assert.Equal([4, 0, 4, 1], Counts(appended));
            // Retention cuts the first bucket.
            await store.ApplyRetentionAsync(new(At(3)), Token);
            var trimmed = await Query();
            Assert.Equal([2, 0, 4, 1], Counts(trimmed));
            Assert.Equal("ref-3", trimmed["items"]![0]!["buckets"]![0]!["first"]!["observation"]!["observationRef"]!.GetValue<string>());
        }
        finally
        {
            directory.Delete(true);
        }
    }
}
