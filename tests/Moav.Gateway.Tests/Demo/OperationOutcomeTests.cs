using System.Net;
using System.Net.Http.Json;
using System.Text.Json.Nodes;
using Moav.Contracts.Errors;
using Moav.Contracts.Observations;
using Moav.Contracts.Requests;

namespace Moav.Gateway.Tests.Demo;

/// <summary>
/// APP-02, verification.md workflow 4: every outcome of a registered operation of the combined adapter, through the public
/// request API, on real time.
/// </summary>
public sealed class OperationOutcomeTests
{
    private const string A = DemoGateway.A;

    /// <summary>Long enough that the operation cannot finish on its own during a test.</summary>
    private static readonly object Endless = new { steps = 20, stepMs = 10_000 };

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Fact]
    public async Task A_valid_submission_is_accepted_durably_and_succeeds_with_its_result()
    {
        await using var gateway = await DemoGateway.StartAsync(manualClock: false);
        var operations = await gateway.GetAsync<JsonObject>($"operations?providerId={A}&limit=100");
        Assert.Contains(operations["items"]!.AsArray(), o => (string)o!["id"]! == "a.generate-sample");

        var id = await gateway.SubmitAsync(gateway.Request(A, "a.generate-sample", new { count = 3 }, "unit-a"));
        var detail = await gateway.WaitForStatusAsync(id, RequestStatus.Succeeded);

        Assert.Equal(3, detail.Outcome!.Result!.Value.GetProperty("samples").GetArrayLength());
        Assert.Null(detail.Outcome.Error);
    }

    [Fact]
    public async Task Input_that_violates_the_schema_is_rejected_and_creates_no_request()
    {
        await using var gateway = await DemoGateway.StartAsync(manualClock: false);

        using var response = await gateway.SubmitRawAsync(gateway.Request(A, "a.generate-sample", new { count = 999 }, "unit-a"));

        Assert.Equal(HttpStatusCode.UnprocessableEntity, response.StatusCode);
        var problem = (await response.Content.ReadFromJsonAsync<JsonObject>(Token))!;
        Assert.Equal(ErrorCodes.InputSchemaInvalid, (string)problem["code"]!);
        Assert.Empty((await gateway.GetAsync<Page<RequestSummary>>("requests?limit=10")).Items);
    }

    [Fact]
    public async Task A_running_operation_is_cancelled()
    {
        await using var gateway = await DemoGateway.StartAsync(manualClock: false);
        var id = await gateway.SubmitAsync(gateway.Request(A, "a.run-steps", Endless));
        await gateway.WaitForStatusAsync(id, RequestStatus.Running);

        using var response = await gateway.Http.PostAsync(DemoGateway.Route($"requests/{id}/cancel"), null, Token);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var detail = await gateway.WaitForStatusAsync(id, RequestStatus.Cancelled);
        Assert.NotNull(detail.CancellationRequestedAt);
        Assert.Null(detail.Outcome!.Result);
    }

    [Fact]
    public async Task An_operation_that_outlives_timeoutMs_times_out()
    {
        await using var gateway = await DemoGateway.StartAsync(manualClock: false);

        var id = await gateway.SubmitAsync(gateway.Request(A, "a.run-steps", Endless, timeoutMs: 500));
        var detail = await gateway.WaitForStatusAsync(id, RequestStatus.TimedOut);

        Assert.Equal(TimeSpan.FromMilliseconds(500), detail.Deadline - detail.AcceptedAt);
        Assert.Null(detail.Outcome!.Result);
    }

    [Fact]
    public async Task Output_that_violates_the_schema_fails_without_publishing_a_result()
    {
        await using var gateway = await DemoGateway.StartAsync(manualClock: false);

        var id = await gateway.SubmitAsync(gateway.Request(A, "a.invalid-output"));
        var detail = await gateway.WaitForStatusAsync(id, RequestStatus.Failed);

        Assert.Equal(ErrorCodes.ProviderOutputInvalid, detail.Outcome!.Error!.Code);
        Assert.Null(detail.Outcome.Result);
    }
}
