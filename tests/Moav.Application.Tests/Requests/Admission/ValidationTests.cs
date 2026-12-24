using System.Text;
using System.Text.Json.Nodes;
using Moav.Application.Requests.Admission;
using Moav.Contracts.Errors;
using Moav.Contracts.Requests;

namespace Moav.Application.Tests.Requests.Admission;

public sealed class ValidationTests
{
    [Theory]
    [InlineData("")]
    [InlineData("{")]
    [InlineData("[]")]
    [InlineData("null")]
    [InlineData("{}")]
    [InlineData("""{"providerId":"demo.uav-a","operationId":"a.fail","operationVersion":1,"input":{}}""")]
    [InlineData("""{"providerId":"demo.uav-a","operationId":"a.fail","operationVersion":1,"idempotencyKey":"","input":{}}""")]
    [InlineData("""{"providerId":"demo.uav-a","operationId":"a.fail","operationVersion":1,"idempotencyKey":"  ","input":{}}""")]
    [InlineData("""{"providerId":"demo.uav-a","operationId":"a.fail","operationVersion":1,"idempotencyKey":7,"input":{}}""")]
    [InlineData("""{"providerId":"demo.uav-a","operationId":"a.fail","operationVersion":1,"idempotencyKey":"k"}""")]
    [InlineData("""{"operationId":"a.fail","operationVersion":1,"idempotencyKey":"k","input":{}}""")]
    [InlineData("""{"providerId":"demo.uav-a","operationVersion":1,"idempotencyKey":"k","input":{}}""")]
    [InlineData("""{"providerId":"demo.uav-a","operationId":"a.fail","operationVersion":"1","idempotencyKey":"k","input":{}}""")]
    [InlineData("""{"providerId":"demo.uav-a","operationId":"a.fail","operationVersion":0,"idempotencyKey":"k","input":{}}""")]
    [InlineData("""{"providerId":"demo.uav-a","operationId":"a.fail","operationVersion":1,"idempotencyKey":"k","input":{},"timeoutMs":0}""")]
    [InlineData("""{"providerId":"demo.uav-a","operationId":"a.fail","operationVersion":1,"idempotencyKey":"k","input":{},"timeoutMs":1.5}""")]
    [InlineData("""{"providerId":"demo.uav-a","operationId":"a.fail","operationVersion":1,"idempotencyKey":"k","input":{},"script":"x"}""")]
    [InlineData("""{"providerId":"demo.uav-a","operationId":"a.fail","operationVersion":1,"idempotencyKey":"k","input":{},"input":{}}""")]
    [InlineData("""{"providerId":"demo.uav-a","operationId":"a.fail","operationVersion":1,"idempotencyKey":"k","input":{"a":1,"a":2}}""")]
    [InlineData("""{"providerId":"demo.uav-a","operationId":"a.fail","operationVersion":1,"idempotencyKey":"k","input":{"a":"\ud800"}}""")]
    [InlineData("""{"providerId":"demo.uav-a","operationId":"a.fail","operationVersion":1,"idempotencyKey":"k","input":1e1000000000000000000}""")]
    public async Task MalformedEnvelopesAreRejected(string body)
    {
        using var harness = new AdmissionHarness();
        await AssertRejectedAsync(harness, await harness.SubmitAsync(body), AdmissionFailure.Malformed, ErrorCodes.ValidationFailed);
    }

    [Fact]
    public async Task InvalidUtf8IsMalformed()
    {
        using var harness = new AdmissionHarness();
        byte[] body = [.. "{\"providerId\":\""u8, 0xff, .. "\"}"u8];
        var outcome = await harness.Service.SubmitAsync(body, TestContext.Current.CancellationToken);
        await AssertRejectedAsync(harness, outcome, AdmissionFailure.Malformed, ErrorCodes.ValidationFailed);
    }

    [Theory]
    [InlineData("demo.uav-a", "a.unknown")]
    [InlineData("demo.other", "a.generate-sample")]
    public async Task OperationsMustBeRegisteredByTheNamedSource(string providerId, string operationId)
    {
        using var harness = new AdmissionHarness();
        var outcome = await harness.SubmitAsync(s =>
        {
            s["providerId"] = providerId;
            s["operationId"] = operationId;
        });
        await AssertRejectedAsync(harness, outcome, AdmissionFailure.UnknownOperation, ErrorCodes.UnknownOperation);
    }

    [Fact]
    public async Task VersionMustMatch()
    {
        using var harness = new AdmissionHarness();
        var outcome = await harness.SubmitAsync(s => s["operationVersion"] = 2);
        await AssertRejectedAsync(harness, outcome, AdmissionFailure.Conflict, ErrorCodes.OperationVersionConflict);
    }

    [Theory]
    [InlineData("a.generate-sample", null, false)] // required
    [InlineData("a.generate-sample", "unit-z", false)]
    [InlineData("a.generate-sample", "unit-a", true)]
    [InlineData("a.run-steps", null, true)] // optional
    [InlineData("a.run-steps", "unit-a2", true)]
    [InlineData("a.run-steps", "unit-z", false)]
    [InlineData("a.fail", null, true)] // none
    [InlineData("a.fail", "unit-a", false)]
    public async Task TargetPolicyIsEnforced(string operationId, string? entityId, bool accepted)
    {
        using var harness = new AdmissionHarness();
        var outcome = await harness.SubmitAsync(s => Use(s, operationId, entityId));

        if (accepted)
        {
            Assert.Null(outcome.Rejection);
        }
        else
        {
            await AssertRejectedAsync(harness, outcome, AdmissionFailure.Unprocessable, ErrorCodes.TargetInvalid);
        }
    }

    [Fact]
    public async Task EntityTypeMustBeAllowed()
    {
        using var harness = new AdmissionHarness();
        var document = JsonNode.Parse(File.ReadAllText(AdmissionHarness.Fixture("operations-catalog.json")))!;
        document["entities"]![1]!["entityType"] = "fictional-station";
        harness.Catalog = Application.Catalog.CatalogCompiler.Compile(
            System.Text.Json.JsonSerializer.Deserialize<Provider.Abstractions.ProviderCatalog>(
                document, Contracts.Serialization.MoavJson.Options)!,
            AdmissionHarness.Adapter);

        var outcome = await harness.SubmitAsync(s => s["entityId"] = "unit-a2");

        await AssertRejectedAsync(harness, outcome, AdmissionFailure.Unprocessable, ErrorCodes.TargetInvalid);
    }

    [Theory]
    [InlineData("""{"steps":0,"stepMs":1}""")]
    [InlineData("""{"steps":1}""")]
    [InlineData("""{"steps":1,"stepMs":1,"extra":true}""")]
    [InlineData("null")]
    public async Task InputMustMatchItsSchema(string input)
    {
        using var harness = new AdmissionHarness();
        var outcome = await harness.SubmitAsync(s =>
        {
            Use(s, "a.run-steps", null);
            s["input"] = JsonNode.Parse(input);
        });
        await AssertRejectedAsync(harness, outcome, AdmissionFailure.Unprocessable, ErrorCodes.InputSchemaInvalid);
    }

    [Theory]
    [InlineData("1e400")]
    [InlineData("-1e400")]
    [InlineData("1e-400")]
    [InlineData("1e999999999999999")]
    [InlineData("123456789012345678901234567890")]
    public async Task ExtremeNumbersAreSchemaFailures(string number)
    {
        using var harness = new AdmissionHarness();
        var outcome = await harness.SubmitAsync(
            """{"providerId":"demo.uav-a","operationId":"a.run-steps","operationVersion":1,"idempotencyKey":"k","input":{"stepMs":0,"steps":""" +
            number + "}}");
        await AssertRejectedAsync(harness, outcome, AdmissionFailure.Unprocessable, ErrorCodes.InputSchemaInvalid);
    }

    [Theory]
    [InlineData(99, false)]
    [InlineData(100, true)]
    [InlineData(120_000, true)]
    [InlineData(120_001, false)]
    public async Task TimeoutMustBeWithinTheOperationBounds(int timeoutMs, bool accepted)
    {
        using var harness = new AdmissionHarness();
        var outcome = await harness.SubmitAsync(s => s["timeoutMs"] = timeoutMs);

        if (accepted)
        {
            Assert.Equal(harness.Time.GetUtcNow().AddMilliseconds(timeoutMs), outcome.Request!.Detail.Deadline);
        }
        else
        {
            await AssertRejectedAsync(harness, outcome, AdmissionFailure.Unprocessable, ErrorCodes.ValidationFailed);
        }
    }

    [Theory]
    [InlineData("idempotencyKey")]
    [InlineData("correlationId")]
    [InlineData("applicationId")]
    [InlineData("clientId")]
    public async Task IdentifiersAreAtMost256Characters(string name)
    {
        using var harness = new AdmissionHarness();
        var over = await harness.SubmitAsync(s => s[name] = new string('a', 257));
        await AssertRejectedAsync(harness, over, AdmissionFailure.Malformed, ErrorCodes.LimitExceeded);
        Assert.Null((await harness.SubmitAsync(s => s[name] = new string('a', 256))).Rejection);
    }

    [Theory]
    [InlineData("providerId", AdmissionFailure.UnknownOperation)]
    [InlineData("operationId", AdmissionFailure.UnknownOperation)]
    [InlineData("entityId", AdmissionFailure.Unprocessable)]
    public async Task CatalogIdentifiersAreBoundedAt256Characters(string name, AdmissionFailure atLimit)
    {
        using var harness = new AdmissionHarness();
        Assert.Equal(atLimit, (await harness.SubmitAsync(s => s[name] = new string('a', 256))).Rejection!.Failure);
        var over = await harness.SubmitAsync(s => s[name] = new string('a', 257));
        await AssertRejectedAsync(harness, over, AdmissionFailure.Malformed, ErrorCodes.LimitExceeded);
    }

    [Theory]
    [InlineData(262_144, true)]
    [InlineData(262_145, false)]
    [InlineData(400_000, false)]
    public async Task InputIsAtMost256KiB(int bytes, bool accepted)
    {
        using var harness = new AdmissionHarness();

        // A string of n characters is n + 2 bytes of JSON.
        var outcome = await harness.SubmitAsync(s => s["input"] = new string('a', bytes - 2));

        Assert.Equal(accepted, outcome.Rejection is null);
        if (!accepted)
        {
            await AssertRejectedAsync(harness, outcome, AdmissionFailure.Malformed, ErrorCodes.LimitExceeded);
        }
    }

    [Theory]
    [InlineData(32, null)]
    [InlineData(33, ErrorCodes.LimitExceeded)]
    [InlineData(100, ErrorCodes.ValidationFailed)]
    public async Task InputIsAtMost32Deep(int depth, string? code)
    {
        using var harness = new AdmissionHarness();
        var body = new StringBuilder(
            """{"providerId":"demo.uav-a","operationId":"a.generate-sample","operationVersion":1,"entityId":"unit-a","idempotencyKey":"k","input":""")
            .Append('[', depth).Append(']', depth).Append('}').ToString();

        var outcome = await harness.SubmitAsync(body);

        Assert.Equal(code, outcome.Rejection?.Code);
    }

    [Fact]
    public async Task UnavailableProviderRejectsNewWork()
    {
        using var harness = new AdmissionHarness { Available = false };
        await AssertRejectedAsync(harness, await harness.SubmitAsync(), AdmissionFailure.Unavailable, ErrorCodes.ProviderUnavailable);
        harness.Available = true;
        harness.Catalog = null;
        await AssertRejectedAsync(harness, await harness.SubmitAsync(), AdmissionFailure.Unavailable, ErrorCodes.ProviderUnavailable);
    }

    [Fact]
    public async Task UnavailableLedgerRejects()
    {
        using var harness = new AdmissionHarness();
        File.Delete(harness.LedgerPath);

        var outcome = await harness.SubmitAsync();

        Assert.Equal(AdmissionFailure.Unavailable, outcome.Rejection!.Failure);
        Assert.Equal(ErrorCodes.LedgerUnavailable, outcome.Rejection.Code);
        Assert.Equal(0, harness.Signals);
        Assert.Empty(harness.Notified);
    }

    [Fact]
    public async Task AcceptanceCommitsContextThenNotifiesAndSignals()
    {
        using var harness = new AdmissionHarness();

        var outcome = await harness.SubmitAsync(s => s["correlationId"] = "c-1");

        var stored = await harness.Ledger.GetAsync(outcome.Request!.Detail.RequestId, TestContext.Current.CancellationToken);
        Assert.Equal(RequestStatus.Accepted, stored!.Detail.Status);
        Assert.Equal(harness.Time.GetUtcNow(), stored.Detail.AcceptedAt);
        Assert.Equal(harness.Time.GetUtcNow().AddSeconds(30), stored.Detail.Deadline);
        Assert.True(harness.Catalog!.TryGetOperation("demo.uav-a", "a.generate-sample", out var plan));
        Assert.Equal(plan.Fingerprint, stored.Context.OperationFingerprint);
        Assert.Equal(AdmissionHarness.Adapter, stored.Context.AdapterInstanceId);
        Assert.Equal(plan.ConcurrencyKey, stored.Context.ConcurrencyKey);
        Assert.Equal(plan.Descriptor.InputSchema, stored.Context.InputSchema);
        Assert.Equal(1, harness.Signals);
        Assert.Equal(1, Assert.Single(harness.Notified).Revision);
    }

    private static void Use(JsonObject submission, string operationId, string? entityId)
    {
        submission["operationId"] = operationId;
        submission["input"] = JsonNode.Parse(operationId switch
        {
            "a.run-steps" => """{"steps":1,"stepMs":0}""",
            "a.fail" => "{}",
            _ => """{"count":1}""",
        });
        if (entityId is null)
        {
            submission.Remove("entityId");
        }
        else
        {
            submission["entityId"] = entityId;
        }
    }

    private static async Task AssertRejectedAsync(AdmissionHarness harness, AdmissionOutcome outcome, AdmissionFailure failure, string code)
    {
        Assert.Null(outcome.Request);
        Assert.NotNull(outcome.Rejection);
        Assert.Equal(failure, outcome.Rejection.Failure);
        Assert.Equal(code, outcome.Rejection.Code);
        Assert.InRange(outcome.Rejection.Detail.Length, 1, 512);
        Assert.Equal(0, await harness.CountAsync());
        Assert.Equal(0, harness.Signals);
    }
}
