using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json.Nodes;
using Moav.Application.Requests.Abstractions;
using Moav.Contracts.Errors;
using Moav.Contracts.Requests;
using static Moav.Gateway.Tests.Requests.Api.RequestGatewayFactory;

namespace Moav.Gateway.Tests.Requests.Api;

public sealed class RequestSubmissionApiTests
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Fact]
    public async Task SubmissionIsCommittedBeforeItIsAcknowledged()
    {
        await using var host = new RequestGatewayFactory();
        using var client = await host.StartAsync();

        using var response = await PostAsync(client, Submission());

        Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
        var body = (await response.Content.ReadFromJsonAsync<JsonObject>(Token))!;
        var id = (string)body["requestId"]!;
        Assert.Equal("accepted", (string)body["status"]!);
        Assert.Equal("1", (string)body["revision"]!);
        Assert.False((bool)body["replayed"]!);
        Assert.Equal("/api/v1/requests/" + id, response.Headers.Location!.ToString());
        Assert.NotNull(await host.Ledger.GetAsync(id, Token));
        var detail = await GetAsync(client, "requests/" + id);
        Assert.Equal(2, (int)detail["input"]!["count"]!);
        Assert.Null(detail["outcome"]);
    }

    [Fact]
    public async Task ConcurrentEquivalentSubmissionsResolveToOneRequest()
    {
        await using var host = new RequestGatewayFactory(maximumPending: 1);
        using var client = await host.StartAsync();

        var ids = await Task.WhenAll(Enumerable.Range(0, 12).Select(_ => SubmitAsync(client, Submission())));

        var id = Assert.Single(ids.Distinct());
        await host.MoveAsync(id, RequestStatus.Running);
        using var replay = await PostAsync(client, Submission());
        var body = (await replay.Content.ReadFromJsonAsync<JsonObject>(Token))!;
        Assert.True((bool)body["replayed"]!);
        Assert.Equal("running", (string)body["status"]!);
        Assert.Single((await host.Ledger.QueryAsync(new RequestQuery(), Token)).Items);
    }

    public static TheoryData<string, HttpStatusCode, string> Rejections()
    {
        static string With(string operationId, Action<JsonObject> change) => Submission("rejected", operationId, change).ToJsonString();
        return new()
        {
            { "{", HttpStatusCode.BadRequest, ErrorCodes.ValidationFailed },
            { With("a.fail", s => s.Remove("idempotencyKey")), HttpStatusCode.BadRequest, ErrorCodes.ValidationFailed },
            { With("a.fail", s => s["input"] = new string('a', 300_000)), HttpStatusCode.BadRequest, ErrorCodes.LimitExceeded },
            { With("a.missing", _ => { }), HttpStatusCode.NotFound, ErrorCodes.UnknownOperation },
            { With("a.fail", s => s["operationVersion"] = 9), HttpStatusCode.Conflict, ErrorCodes.OperationVersionConflict },
            { With("a.run-steps", s => s["input"] = new JsonObject()), HttpStatusCode.UnprocessableEntity, ErrorCodes.InputSchemaInvalid },
            { With("a.fail", s => s["entityId"] = "unit-a"), HttpStatusCode.UnprocessableEntity, ErrorCodes.TargetInvalid },
        };
    }

    [Theory]
    [MemberData(nameof(Rejections))]
    public async Task RejectionsAreProblemsAndCreateNothing(string body, HttpStatusCode status, string code)
    {
        await using var host = new RequestGatewayFactory();
        using var client = await host.StartAsync();

        using var response = await PostAsync(client, body);

        var problem = await Problems.AssertAsync(response, status, code);
        Assert.InRange(problem.GetRawText().Length, 1, 2048);
        Assert.Empty((await host.Ledger.QueryAsync(new RequestQuery(), Token)).Items);
    }

    [Fact]
    public async Task ProblemsCarryTheCorrelationId()
    {
        await using var host = new RequestGatewayFactory();
        using var client = await host.StartAsync();

        using var response = await PostAsync(client, Submission(operationId: "a.missing", change: s => s["correlationId"] = "c-9"));

        var problem = await Problems.AssertAsync(response, HttpStatusCode.NotFound, ErrorCodes.UnknownOperation);
        Assert.Equal("c-9", problem.GetProperty("correlationId").GetString());
    }

    [Fact]
    public async Task KeyConflictAndCapacityDoNotAffectReplay()
    {
        await using var host = new RequestGatewayFactory(maximumPending: 1);
        using var client = await host.StartAsync();
        var id = await SubmitAsync(client, Submission());

        using var conflict = await PostAsync(client, Submission(change: s => s["input"] = JsonNode.Parse("""{"count":3}""")));
        await Problems.AssertAsync(conflict, HttpStatusCode.Conflict, ErrorCodes.IdempotencyKeyConflict);
        using var full = await PostAsync(client, Submission("other"));
        await Problems.AssertAsync(full, HttpStatusCode.TooManyRequests, ErrorCodes.LimitExceeded);
        host.ProviderAvailable = false;
        using var unavailable = await PostAsync(client, Submission("third"));
        await Problems.AssertAsync(unavailable, HttpStatusCode.ServiceUnavailable, ErrorCodes.ProviderUnavailable);

        Assert.Equal(id, await SubmitAsync(client, Submission()));
        Assert.Single((await host.Ledger.QueryAsync(new RequestQuery(), Token)).Items);
    }

    [Fact]
    public async Task UnavailableLedgerIsReported()
    {
        await using var host = new RequestGatewayFactory();
        using var client = await host.StartAsync();
        File.Delete(host.LedgerPath);

        using var submit = await PostAsync(client, Submission());
        await Problems.AssertAsync(submit, HttpStatusCode.ServiceUnavailable, ErrorCodes.LedgerUnavailable);
        foreach (var path in new[] { "requests", "requests/req-1", "requests/req-1/events" })
        {
            using var response = await client.GetAsync(Route(path), Token);
            await Problems.AssertAsync(response, HttpStatusCode.ServiceUnavailable, ErrorCodes.LedgerUnavailable);
        }

        using var cancel = await client.PostAsync(Route("requests/req-1/cancel"), null, Token);
        await Problems.AssertAsync(cancel, HttpStatusCode.ServiceUnavailable, ErrorCodes.LedgerUnavailable);
    }

    [Fact]
    public async Task HostWithAnUnusableLedgerReportsRequestsUnavailable()
    {
        await using var host = new RequestGatewayFactory(ledgerAvailable: false);
        using var client = await host.StartAsync();

        using var submit = await PostAsync(client, Submission());
        await Problems.AssertAsync(submit, HttpStatusCode.ServiceUnavailable, ErrorCodes.LedgerUnavailable);
        using var list = await client.GetAsync(Route("requests"), Token);
        await Problems.AssertAsync(list, HttpStatusCode.ServiceUnavailable, ErrorCodes.LedgerUnavailable);
        using var cancel = await client.PostAsync(Route("requests/req-1/cancel"), null, Token);
        await Problems.AssertAsync(cancel, HttpStatusCode.ServiceUnavailable, ErrorCodes.LedgerUnavailable);
        Assert.NotEmpty((await GetAsync(client, "operations"))["items"]!.AsArray());
        Assert.Equal(RequestGatewayFactory.ForeignContent, await File.ReadAllTextAsync(host.RuntimeLedgerPath, Token));
    }

    [Fact]
    public async Task OnlyJsonIsAccepted()
    {
        await using var host = new RequestGatewayFactory();
        using var client = await host.StartAsync();
        using var content = new StringContent(Submission().ToJsonString(), Encoding.UTF8, "text/plain");

        using var response = await client.PostAsync(Route("requests"), content, Token);

        await Problems.AssertAsync(response, HttpStatusCode.UnsupportedMediaType, ErrorCodes.ValidationFailed);
    }
}
