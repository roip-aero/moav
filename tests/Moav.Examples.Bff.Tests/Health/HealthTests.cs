using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.AspNetCore.Builder;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Moav.Client;
using Moav.Examples.Bff.Downstream;
using Moav.Examples.Bff.Hosting;
using Moav.Examples.Bff.Records;
using Moav.Examples.Bff.Tests.Fakes;
using Moav.Examples.Bff.Tests.Hosting;

namespace Moav.Examples.Bff.Tests.Health;

/// <summary>The probes: the BFF's own health and the state of its upstreams are separate answers.</summary>
public sealed class HealthTests : IDisposable
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase) },
    };

    private readonly string directory = Directory.CreateTempSubdirectory("moav-bff-health-").FullName;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        try
        {
            Directory.Delete(directory, recursive: true);
        }
        catch (IOException)
        {
            // A stopped host can hold a file a moment longer; a leftover temporary directory fails no test.
        }
    }

    [Fact]
    public async Task Without_a_gateway_the_bff_is_live_ready_and_serves_its_stored_records()
    {
        var reading = new ReadingDto("synthetic-stream", JsonElement.Parse("12.5"), "m", null,
            new DateTimeOffset(2030, 1, 2, 3, 4, 5, TimeSpan.Zero), ReadingQuality.Good, false);
        new RecordStore(Path.Combine(directory, "bff.db")).Commit(
            "primary", [new("synthetic-occurrence", reading)], new(new("lineage", "token"), null), []);

        await using var bff = await StartAsync(new Uri("http://127.0.0.1:1/"));
        using var http = Http(bff);

        Assert.Equal(HttpStatusCode.OK, await StatusAsync(http, "health/live"));
        var (status, ready) = await ReadyAsync(http);
        Assert.Equal(HttpStatusCode.OK, status);
        Assert.Equal("Healthy", ready.GetProperty("status").GetString());
        Assert.Equal("Healthy", ready.GetProperty("entries").GetProperty("database").GetProperty("status").GetString());
        var upstream = Assert.Single(ready.GetProperty("upstream").EnumerateArray());
        Assert.Equal("primary", upstream.GetProperty("gateway").GetString());
        Assert.NotEqual("connected", upstream.GetProperty("state").GetString());

        var stored = await http.GetFromJsonAsync<ReadingDto[]>(new Uri("api/records?gateway=primary", UriKind.Relative), Json, Ct);
        Assert.Equal("synthetic-stream", Assert.Single(stored!).Stream);
    }

    [Fact]
    public async Task The_upstream_state_follows_the_gateway_while_the_bff_stays_healthy()
    {
        var observations = new GatewayObservations();
        var history = Path.Combine(directory, "history.db");
        var gateway = await TestGateway.StartAsync(history, observations);
        var port = gateway.BaseAddress.Port;
        await using var bff = await StartAsync(gateway.BaseAddress);
        using var http = Http(bff);
        await Poll.UntilAsync(async () => await UpstreamAsync(http) == "connected", "a connected upstream");
        await Poll.UntilAsync(
            () => bff.Services.GetRequiredService<RecordStore>().Count("primary") > 0, "local records");

        await gateway.DisposeAsync();
        await Poll.UntilAsync(async () => await UpstreamAsync(http) != "connected", "the upstream to be lost");
        Assert.True(await UpstreamAsync(http) is "reconnecting" or "unavailable");
        Assert.Equal(HttpStatusCode.OK, await StatusAsync(http, "health/live"));
        Assert.Equal(HttpStatusCode.OK, (await ReadyAsync(http)).Status);
        Assert.NotEmpty((await http.GetFromJsonAsync<ReadingDto[]>(new Uri("api/records?gateway=primary", UriKind.Relative), Json, Ct))!);

        await using var again = await TestGateway.StartAsync(history, observations, port);
        await Poll.UntilAsync(async () => await UpstreamAsync(http) == "connected", "the upstream to return");
    }

    [Fact]
    public async Task An_unusable_database_fails_readiness_but_not_liveness()
    {
        await using var bff = await StartAsync(new Uri("http://127.0.0.1:1/"));
        using var http = Http(bff);
        await using (var db = new SqliteConnection($"Data Source={Path.Combine(directory, "bff.db")}"))
        {
            await db.OpenAsync(Ct);
            await using var drop = db.CreateCommand();
            drop.CommandText = "DROP TABLE checkpoints";
            await drop.ExecuteNonQueryAsync(Ct);
        }

        var (status, ready) = await ReadyAsync(http);

        Assert.Equal(HttpStatusCode.ServiceUnavailable, status);
        Assert.Equal("Unhealthy", ready.GetProperty("status").GetString());
        Assert.DoesNotContain("checkpoints", ready.GetRawText(), StringComparison.Ordinal);
        Assert.Equal(HttpStatusCode.OK, await StatusAsync(http, "health/live"));
    }

    [Fact]
    public void The_connection_state_tells_reconnecting_from_unavailable()
    {
        var client = FakeClient.Create();
        var status = ConnectionStatus.Disconnected;
        client.Status = () => status;
        var link = new GatewayLink("primary", client.Client, TimeProvider.System);
        UpstreamConnection At(ConnectionStatus next)
        {
            status = next;
            return link.Connection();
        }

        // Before the first connection there is nothing to reconnect to.
        Assert.Equal(UpstreamConnection.Unavailable, At(ConnectionStatus.Disconnected));
        Assert.Equal(UpstreamConnection.Unavailable, At(ConnectionStatus.Connecting));
        Assert.Equal(UpstreamConnection.Connected, At(ConnectionStatus.Connected));
        Assert.Equal(UpstreamConnection.Reconnecting, At(ConnectionStatus.Reconnecting));
        Assert.Equal(UpstreamConnection.Reconnecting, At(ConnectionStatus.Connecting));
        Assert.Equal(UpstreamConnection.Unavailable, At(ConnectionStatus.Disconnected));
        Assert.Equal(UpstreamConnection.Unavailable, At(ConnectionStatus.Incompatible));
    }

    private async Task<WebApplication> StartAsync(Uri gateway)
    {
        var app = BffHost.Build(
            [
                "--urls=http://127.0.0.1:0",
                "--environment=Production",
                $"--contentRoot={directory}",
                "--Bff:Gateways:0:Name=primary",
                $"--Bff:Gateways:0:BaseAddress={gateway}",
                "--Bff:DatabasePath=bff.db",
                "--Bff:CollectIntervalMs=100",
                "--Bff:RetryDelayMs=100",
            ],
            builder => builder.Logging.ClearProviders());
        await app.StartAsync(Ct);
        return app;
    }

    private static HttpClient Http(WebApplication bff) => new() { BaseAddress = new Uri(bff.Urls.First() + "/") };

    private static async Task<HttpStatusCode> StatusAsync(HttpClient http, string path)
    {
        using var response = await http.GetAsync(new Uri(path, UriKind.Relative), Ct);
        return response.StatusCode;
    }

    private static async Task<(HttpStatusCode Status, JsonElement Body)> ReadyAsync(HttpClient http)
    {
        using var response = await http.GetAsync(new Uri("health/ready", UriKind.Relative), Ct);
        return (response.StatusCode, await response.Content.ReadFromJsonAsync<JsonElement>(Ct));
    }

    private static async Task<string> UpstreamAsync(HttpClient http) =>
        (await ReadyAsync(http)).Body.GetProperty("upstream")[0].GetProperty("state").GetString()!;
}
