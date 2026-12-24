using System.Net;
using System.Net.Http.Json;
using System.Text.Json.Nodes;

namespace Moav.Gateway.Tests.History.Integration;

/// <summary>Restart, retention, lineage and coverage evidence against the real gateway and SQLite recorder.</summary>
public sealed class M4RecoveryTests : IDisposable
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;
    private readonly DirectoryInfo directory = Directory.CreateTempSubdirectory("moav-m4-");

    public void Dispose() => directory.Delete(true);

    private string Database(string name) => Path.Combine(directory.FullName, name + ".sqlite");

    private static async Task<JsonNode> SendAsync(M4Gateway gateway, string path, object? body = null,
        HttpStatusCode status = HttpStatusCode.OK)
    {
        using var http = new HttpClient { BaseAddress = gateway.Address };
        var route = new Uri("api/v1/" + path, UriKind.Relative);
        using var response = body is null ? await http.GetAsync(route, Token) : await http.PostAsJsonAsync(route, body, Token);
        Assert.Equal(status, response.StatusCode);
        return (await response.Content.ReadFromJsonAsync<JsonNode>(Token))!;
    }

    private static async Task<JsonNode> CoverageAsync(M4Gateway gateway, DateTimeOffset from, DateTimeOffset to) =>
        (await SendAsync(gateway, $"history/availability?from={from.UtcDateTime:O}&to={to.UtcDateTime:O}"))["receiptCoverage"]!;

    private static async Task<JsonNode> PositionAsync(M4Gateway gateway) =>
        (await SendAsync(gateway, "history/availability"))["committedPosition"]!.DeepClone();

    private static int[] Levels(JsonNode page) =>
        [.. page["items"]!.AsArray().Select(i => i!["report"]!["data"]!["sampleLevel"]!.GetValue<int>())];

    [Fact]
    public async Task CheckpointRecoversStrictlyAfterThroughAPinnedBoundaryAcrossRestartAndRevisions()
    {
        var path = Database("restart");
        JsonNode checkpoint;
        await using (var gateway = await M4Gateway.StartAsync(TimeProvider.System, path, token: Token))
        {
            await gateway.EmitAsync("unit-a", [1]);
            checkpoint = await PositionAsync(gateway);
            await gateway.EmitAsync("unit-a", [2, 3]);
        }

        await using var restarted = await M4Gateway.StartAsync(TimeProvider.System, path, "demo-a-r2", token: Token);
        await restarted.EmitAsync("unit-a", [4]);
        var first = await SendAsync(restarted, "history/recovery/query", new { after = checkpoint, limit = 1 });
        await restarted.EmitAsync("unit-a", [5]);
        var rest = await SendAsync(restarted, "history/recovery/query",
            new { after = first["items"]![0]!["position"], through = first["through"] });

        Assert.Equal([2], Levels(first));
        Assert.Equal([3, 4], Levels(rest));
        Assert.False(rest["hasMore"]!.GetValue<bool>());
        Assert.Equal("demo-a-r1", first["items"]![0]!["report"]!["catalogRevision"]!.ToString());
        Assert.Equal("demo-a-r2", rest["items"]![1]!["report"]!["catalogRevision"]!.ToString());
    }

    [Fact]
    public async Task RetentionExpiryAndNewLineageFailExplicitly()
    {
        JsonNode checkpoint;
        await using (var gateway = await M4Gateway.StartAsync(TimeProvider.System, Database("first"), token: Token))
        {
            var from = gateway.Clock.GetUtcNow();
            checkpoint = await PositionAsync(gateway);
            await gateway.EmitAsync("unit-a", [1]);
            await gateway.RetainAsync(Token);
            var expired = await SendAsync(gateway, "history/recovery/query", new { after = checkpoint }, HttpStatusCode.Gone);
            Assert.Equal("CHECKPOINT_EXPIRED", expired["code"]!.ToString());
            Assert.Equal("partial", (await CoverageAsync(gateway, from, gateway.Clock.GetUtcNow()))["status"]!.ToString());
        }

        await using var fresh = await M4Gateway.StartAsync(TimeProvider.System, Database("second"), token: Token);
        var foreign = await SendAsync(fresh, "history/recovery/query", new { after = checkpoint }, HttpStatusCode.Conflict);
        Assert.Equal("CHECKPOINT_FOREIGN", foreign["code"]!.ToString());
    }

    [Fact]
    public async Task RecordedLossIsPartialAndASilentSourceStaysSeparateFromRecorderContinuity()
    {
        await using var gateway = await M4Gateway.StartAsync(TimeProvider.System, Database("coverage"), token: Token);
        var from = gateway.Clock.GetUtcNow().AddMilliseconds(1);
        await Task.Delay(50, Token);
        var quiet = await CoverageAsync(gateway, from, gateway.Clock.GetUtcNow());
        var current = await SendAsync(gateway, "current/signals/query",
            new { streams = new[] { new { providerId = "demo.uav-a", entityId = "unit-a", signalId = "a.level" } } });

        Assert.Equal("complete", quiet["status"]!.ToString());
        Assert.Null(current["items"]![0]!["latest"]);

        var lossAt = gateway.Clock.GetUtcNow();
        await gateway.Store.RecordLossAsync(new(new(lossAt, lossAt.AddTicks(1)), "recordingOverflow", false, 3), Token);
        await Task.Delay(20, Token);
        var lossy = await CoverageAsync(gateway, from, gateway.Clock.GetUtcNow());

        Assert.Equal("partial", lossy["status"]!.ToString());
        Assert.Equal("recordingOverflow", Assert.Single(lossy["gaps"]!.AsArray())!["reason"]!.ToString());
    }

    [Fact]
    public async Task AnIntervalWithoutACleanStopIsUnknown()
    {
        var path = Database("running");
        var crashed = Database("crashed");
        DateTimeOffset from;
        await using (var gateway = await M4Gateway.StartAsync(TimeProvider.System, path, token: Token))
        {
            from = gateway.Clock.GetUtcNow().AddMilliseconds(1);
            await gateway.EmitAsync("unit-a", [1]);
            // Copy the files while the recorder runs: what a killed process leaves behind, with no Stopped marker.
            foreach (var suffix in new[] { "", "-wal" })
            {
                if (File.Exists(path + suffix))
                {
                    await using var source = new FileStream(path + suffix, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                    await using var target = File.Create(crashed + suffix);
                    await source.CopyToAsync(target, Token);
                }
            }
        }

        await Task.Delay(50, Token);
        await using var restarted = await M4Gateway.StartAsync(TimeProvider.System, crashed, token: Token);
        await Task.Delay(20, Token);
        var coverage = await CoverageAsync(restarted, from, restarted.Clock.GetUtcNow());
        var position = await PositionAsync(restarted);

        Assert.Equal("unknown", coverage["status"]!.ToString());
        Assert.NotNull(position["lineage"]);
    }
}
