using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;
using Moav.Contracts.Errors;
using Moav.Contracts.Requests;
using static Moav.Gateway.Tests.Requests.Api.RequestGatewayFactory;

namespace Moav.Gateway.Tests.Requests.Api;

public sealed class RequestQueryApiTests
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Fact]
    public async Task QueuedCancellationIsImmediateAndRepeatable()
    {
        await using var host = new RequestGatewayFactory();
        using var client = await host.StartAsync();
        var id = await SubmitAsync(client, Submission());

        var first = await CancelAsync(client, id);
        var second = await CancelAsync(client, id);

        Assert.Equal("cancelled", (string)first["status"]!);
        Assert.Equal("2", (string)first["revision"]!);
        Assert.Equal(first.ToJsonString(), second.ToJsonString());
    }

    [Fact]
    public async Task RunningCancellationDependsOnTheOperation()
    {
        await using var host = new RequestGatewayFactory();
        using var client = await host.StartAsync();
        var cancellable = await SubmitAsync(client, Submission("a", "a.run-steps"));
        var other = await SubmitAsync(client, Submission("b"));
        await host.MoveAsync(cancellable, RequestStatus.Running);
        await host.MoveAsync(other, RequestStatus.Running);

        var requested = await CancelAsync(client, cancellable);
        Assert.Equal("cancellationRequested", (string)requested["status"]!);
        Assert.NotNull(requested["cancellationRequestedAt"]);
        Assert.Equal(requested.ToJsonString(), (await CancelAsync(client, cancellable)).ToJsonString());
        using var conflict = await client.PostAsync(Route($"requests/{other}/cancel"), null, Token);
        await Problems.AssertAsync(conflict, HttpStatusCode.Conflict, ErrorCodes.RequestNotCancellable);
        Assert.Equal("running", (string)(await GetAsync(client, "requests/" + other))["status"]!);

        // A terminal request is returned unchanged.
        await host.MoveAsync(other, RequestStatus.Succeeded, """{"samples":[1]}""");
        Assert.Equal("succeeded", (string)(await CancelAsync(client, other))["status"]!);
    }

    [Theory]
    [InlineData("requests/req-unknown")]
    [InlineData("requests/req-unknown/events")]
    public async Task UnknownRequestsAreNotFound(string path)
    {
        await using var host = new RequestGatewayFactory();
        using var client = await host.StartAsync();

        using var response = await client.GetAsync(Route(path), Token);
        await Problems.AssertAsync(response, HttpStatusCode.NotFound, ErrorCodes.NotFound);
        using var cancel = await client.PostAsync(Route("requests/req-unknown/cancel"), null, Token);
        await Problems.AssertAsync(cancel, HttpStatusCode.NotFound, ErrorCodes.NotFound);
    }

    [Fact]
    public async Task ResultsAreReadWithoutAHubAndExplicitNullIsPreserved()
    {
        await using var host = new RequestGatewayFactory();
        using var client = await host.StartAsync();
        var sampled = await SubmitAsync(client, Submission("a"));
        var acknowledged = await SubmitAsync(client, Submission("b", "a.acknowledge"));
        foreach (var (id, result) in new[] { (sampled, """{"samples":[41,7]}"""), (acknowledged, "null") })
        {
            await host.MoveAsync(id, RequestStatus.Running);
            await host.MoveAsync(id, RequestStatus.Succeeded, result);
        }

        var outcome = (await GetAsync(client, "requests/" + sampled))["outcome"]!.AsObject();
        Assert.Equal(41, (int)outcome["result"]!["samples"]![0]!);
        var empty = (await GetAsync(client, "requests/" + acknowledged))["outcome"]!.AsObject();
        Assert.True(empty.TryGetPropertyValue("result", out var value));
        Assert.Null(value);
        var items = (await GetAsync(client, "requests"))["items"]!.AsArray();
        Assert.All(items, item => Assert.True((bool)item!["hasResult"]!));
        Assert.All(items, item => Assert.Null(item!["input"]));
    }

    [Theory]
    [InlineData("applicationId=app-1", "a")]
    [InlineData("clientId=client-2", "b")]
    [InlineData("correlationId=c-3", "c")]
    [InlineData("from=2030-01-01T00:01:00Z&to=2030-01-01T00:02:00Z", "b")]
    [InlineData("to=2030-01-01T00:01:00Z", "a")]
    [InlineData("operationId=a.run-steps", "b")]
    [InlineData("status=cancelled", "c")]
    [InlineData("providerId=demo.uav-a&status=accepted", "b,a")]
    [InlineData("providerId=demo.other", "")]
    [InlineData("applicationId=app-1&clientId=client-2", "")]
    public async Task ListFiltersCombine(string query, string expected)
    {
        await using var host = new RequestGatewayFactory();
        using var client = await host.StartAsync();
        var keys = new Dictionary<string, string>(StringComparer.Ordinal);
        var number = 0;
        foreach (var (key, operation) in new[] { ("a", "a.acknowledge"), ("b", "a.run-steps"), ("c", "a.generate-sample") })
        {
            number++;
            keys[await SubmitAsync(client, Submission(key, operation, s =>
            {
                s["applicationId"] = $"app-{number}";
                s["clientId"] = $"client-{number}";
                s["correlationId"] = $"c-{number}";
            }))] = key;
            host.Time.Advance(TimeSpan.FromMinutes(1));
        }

        await host.MoveAsync(keys.Single(k => k.Value == "c").Key, RequestStatus.Cancelled);

        var page = await GetAsync(client, "requests?" + query);

        Assert.Equal(expected, string.Join(',', page["items"]!.AsArray().Select(i => keys[(string)i!["requestId"]!])));
        Assert.False((bool)page["hasMore"]!);
    }

    [Fact]
    public async Task ListAndEventsArePagedByCursor()
    {
        await using var host = new RequestGatewayFactory();
        using var client = await host.StartAsync();
        var ids = new List<string>();
        for (var i = 0; i < 5; i++)
        {
            // Equal acceptance times must still page without gaps or repeats.
            ids.Add(await SubmitAsync(client, Submission($"k-{i}")));
        }

        var seen = await PagesAsync(client, "requests?limit=2", item => (string)item["requestId"]!);
        Assert.Equal(Enumerable.Reverse(ids), seen);

        await host.MoveAsync(ids[0], RequestStatus.Running);
        await host.MoveAsync(ids[0], RequestStatus.Succeeded, """{"samples":[]}""");
        var events = await PagesAsync(client, $"requests/{ids[0]}/events?limit=2",
            item => $"{item["revision"]}:{item["status"]}:{item["hasResult"]}");
        Assert.Equal(["1:accepted:false", "2:running:false", "3:succeeded:true"], events);
    }

    [Theory]
    [InlineData("requests?limit=0")]
    [InlineData("requests?limit=501")]
    [InlineData("requests?limit=x")]
    [InlineData("requests?cursor=nonsense")]
    [InlineData("requests?status=done")]
    [InlineData("requests?status=1")]
    [InlineData("requests?from=yesterday")]
    [InlineData("requests?from=2030-01-01T00:00:00")]
    [InlineData("requests?to=2030-01-01T02:00:00%2B02:00")]
    [InlineData("requests?from=2030-01-02T00:00:00Z&to=2030-01-01T00:00:00Z")]
    [InlineData("requests?clientId=")]
    [InlineData("requests/req-1/events?limit=501")]
    [InlineData("requests/req-1/events?cursor=nonsense")]
    public async Task InvalidQueriesAreRejected(string path)
    {
        await using var host = new RequestGatewayFactory();
        using var client = await host.StartAsync();

        using var response = await client.GetAsync(Route(path), Token);

        await Problems.AssertAsync(response, HttpStatusCode.BadRequest, ErrorCodes.ValidationFailed);
    }

    [Fact]
    public async Task OperationsAreSearchableAndSourceFiltered()
    {
        await using var host = new RequestGatewayFactory();
        using var client = await host.StartAsync();

        var all = await GetAsync(client, "operations?providerId=demo.uav-a&limit=2");
        Assert.Equal(2, all["items"]!.AsArray().Count);
        Assert.True((bool)all["hasMore"]!);
        var found = await GetAsync(client, "operations?search=PROGRESS");
        Assert.Equal("a.run-steps", (string)Assert.Single(found["items"]!.AsArray())!["id"]!);
        Assert.Empty((await GetAsync(client, "operations?providerId=demo.other"))["items"]!.AsArray());
        var one = await GetAsync(client, "operations/a.run-steps?providerId=demo.uav-a");
        Assert.True((bool)one["cancellable"]!);
        Assert.Equal("optional", (string)one["target"]!["requirement"]!);
        foreach (var path in new[] { "operations/a.missing", "operations/a.run-steps?providerId=demo.other" })
        {
            using var missing = await client.GetAsync(Route(path), Token);
            await Problems.AssertAsync(missing, HttpStatusCode.NotFound, ErrorCodes.NotFound);
        }
    }

    [Fact]
    public async Task OpenApiDeclaresResponsesAndErrorsOfEveryRoute()
    {
        await using var host = new RequestGatewayFactory();
        using var client = await host.StartAsync();
        using var document = JsonDocument.Parse(await client.GetStringAsync(new Uri("/openapi/v1.json", UriKind.Relative), Token));
        var paths = document.RootElement.GetProperty("paths");
        foreach (var (path, method, success, errors) in new (string, string, string, string[])[]
        {
            ("operations", "get", "200", ["400", "503"]),
            ("operations/{id}", "get", "200", ["400", "404", "503"]),
            ("requests", "post", "202", ["400", "404", "409", "415", "422", "429", "503"]),
            ("requests", "get", "200", ["400", "503"]),
            ("requests/{requestId}", "get", "200", ["404", "503"]),
            ("requests/{requestId}/cancel", "post", "200", ["404", "409", "503"]),
            ("requests/{requestId}/events", "get", "200", ["400", "404", "503"]),
        })
        {
            var responses = paths.GetProperty("/api/v1/" + path).GetProperty(method).GetProperty("responses");
            Assert.True(responses.GetProperty(success).GetProperty("content").GetProperty("application/json").TryGetProperty("schema", out _));
            foreach (var status in errors)
            {
                var schema = responses.GetProperty(status).GetProperty("content").GetProperty("application/problem+json").GetProperty("schema");
                Assert.EndsWith("ProblemDetails", schema.GetProperty("$ref").GetString(), StringComparison.Ordinal);
            }
        }

        var submit = paths.GetProperty("/api/v1/requests").GetProperty("post");
        Assert.True(submit.GetProperty("requestBody").GetProperty("required").GetBoolean());
        Assert.True(submit.GetProperty("responses").GetProperty("202").GetProperty("headers").TryGetProperty("Location", out _));
    }

    private static async Task<JsonObject> CancelAsync(HttpClient client, string id)
    {
        using var response = await client.PostAsync(Route($"requests/{id}/cancel"), null, Token);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return JsonNode.Parse(await response.Content.ReadAsStringAsync(Token))!.AsObject();
    }

    private static async Task<List<string>> PagesAsync(HttpClient client, string path, Func<JsonNode, string> select)
    {
        var seen = new List<string>();
        string? cursor = null;
        do
        {
            var page = await GetAsync(client, cursor is null ? path : $"{path}&cursor={cursor}");
            var items = page["items"]!.AsArray();
            Assert.InRange(items.Count, 1, 2);
            seen.AddRange(items.Select(item => select(item!)));
            cursor = (string?)page["nextCursor"];
            Assert.Equal(cursor is not null, (bool)page["hasMore"]!);
        }
        while (cursor is not null);
        return seen;
    }
}
