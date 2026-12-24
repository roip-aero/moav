using System.Reflection;
using System.Text.Json;
using Moav.Contracts.Catalog;
using Moav.Contracts.Errors;
using Moav.Contracts.Observations;
using Moav.Contracts.Requests;
using Moav.Contracts.Serialization;
using Moav.Contracts.Subscriptions;
using Moav.Provider.Abstractions;

namespace Moav.Contracts.Tests.Requests;

public sealed class RequestWireTests
{
    private static readonly JsonElement Wire = Load("wire.json");

    private static JsonElement Load(string name)
    {
        using var document = JsonDocument.Parse(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "fixtures", "requests", name)));
        return document.RootElement.Clone();
    }

    private static T RoundTrip<T>(JsonElement expected)
    {
        var value = expected.Deserialize<T>(MoavJson.Options)!;
        var actual = JsonSerializer.SerializeToElement(value, MoavJson.Options);
        Assert.True(JsonElement.DeepEquals(expected, actual), $"Expected {expected.GetRawText()} but wrote {actual.GetRawText()}");
        return value;
    }

    [Fact]
    public void Enum_values_have_fixed_wire_names()
    {
        Assert.Equal(Wire.GetProperty("statuses").EnumerateArray().Select(s => s.GetString()), Names<RequestStatus>());
        Assert.Equal(Wire.GetProperty("targetRequirements").EnumerateArray().Select(s => s.GetString()), Names<OperationTargetRequirement>());

        static IEnumerable<string> Names<T>()
            where T : struct, Enum =>
            Enum.GetValues<T>().Select(v => JsonSerializer.SerializeToElement(v, MoavJson.Options).GetString()!);
    }

    [Fact]
    public void Submissions_round_trip_including_an_explicit_null_input()
    {
        var submit = RoundTrip<SubmitRequest>(Wire.GetProperty("submit"));
        Assert.Equal(45_000, submit.TimeoutMs);

        var value = Wire.GetProperty("submitNullInput").Deserialize<SubmitRequest>(MoavJson.Options)!;
        Assert.Equal(JsonValueKind.Null, value.Input.ValueKind);
        Assert.True(JsonElement.DeepEquals(
            Wire.GetProperty("submitNullInput"), JsonSerializer.SerializeToElement(value, MoavJson.Options)));
    }

    [Fact]
    public void A_submission_without_input_is_malformed()
    {
        const string Json = """{"providerId":"demo.uav-a","operationId":"a.fail","operationVersion":1,"idempotencyKey":"k"}""";
        Assert.Throws<JsonException>(() => JsonSerializer.Deserialize<SubmitRequest>(Json, MoavJson.Options));
    }

    [Theory]
    [InlineData("accepted", false)]
    [InlineData("replayed", true)]
    public void Accepted_and_replay_responses_round_trip(string name, bool replayed)
    {
        var response = Wire.GetProperty(name);
        var body = RoundTrip<RequestAccepted>(response.GetProperty("body"));
        Assert.Equal(replayed, body.Replayed);
        Assert.Equal(202, response.GetProperty("status").GetInt32());
        Assert.EndsWith(body.RequestId, response.GetProperty("location").GetString(), StringComparison.Ordinal);
    }

    [Fact]
    public void Details_round_trip_and_distinguish_a_null_result_from_no_result()
    {
        var details = Wire.GetProperty("details").EnumerateObject()
            .ToDictionary(p => p.Name, p => RoundTrip<RequestDetail>(p.Value));

        Assert.Equal(JsonValueKind.Null, details["succeededNullResult"].Outcome!.Result!.Value.ValueKind);
        Assert.Null(details["cancelled"].Outcome!.Result);
        Assert.True(details["invalidOutput"].Outcome!.EffectUncertain);
        Assert.Equal(ErrorCodes.ProviderOutputInvalid, details["invalidOutput"].Outcome!.Error!.Code);
        Assert.Null(details["accepted"].Outcome);
    }

    [Fact]
    public void Lists_events_and_notifications_round_trip()
    {
        RoundTrip<Page<RequestSummary>>(Wire.GetProperty("summaries"));
        RoundTrip<Page<RequestEvent>>(Wire.GetProperty("events"));
        foreach (var filter in Wire.GetProperty("subscriptions").EnumerateObject())
        {
            RoundTrip<SubscribeRequestsRequest>(filter.Value);
        }

        RoundTrip<RequestSubscriptionAck>(Wire.GetProperty("subscriptionAck"));
        RoundTrip<RequestSubscriptionAck>(Wire.GetProperty("subscriptionRejected"));
        RoundTrip<RequestChanged>(Wire.GetProperty("requestChanged"));
        RoundTrip<RequestChanged>(Wire.GetProperty("requestChangedProgress"));
        Assert.Equal(["RequestChanged", "SubscribeRequests", "RequestSubscriptionAck"],
            [HubNames.RequestChanged, HubNames.SubscribeRequests, HubNames.RequestSubscriptionAck]);
    }

    [Fact]
    public void Error_fixtures_use_declared_codes()
    {
        var declared = typeof(ErrorCodes).GetFields(BindingFlags.Public | BindingFlags.Static)
            .Select(f => (string)f.GetRawConstantValue()!).ToHashSet(StringComparer.Ordinal);
        var errors = Wire.GetProperty("errors").EnumerateArray().ToList();

        Assert.All(errors, e => Assert.Contains(e.GetProperty("code").GetString()!, declared));
        Assert.Equal([400, 404, 409, 422, 429, 503], errors.Select(e => e.GetProperty("status").GetInt32()).Distinct().Order());
        Assert.Contains(Wire.GetProperty("problem").GetProperty(ProblemExtensions.Code).GetString()!, declared);
    }

    [Fact]
    public void Fingerprint_vectors_are_well_formed_submissions()
    {
        var fixture = Load("fingerprints.json");
        var submissions = fixture.GetProperty("vectors").EnumerateArray().Select(v => v.GetProperty("submission"))
            .Append(fixture.GetProperty("base"));

        Assert.All(submissions, s => Assert.NotNull(JsonSerializer.Deserialize<SubmitRequest>(s.GetString()!, MoavJson.Options)));
    }

    [Fact]
    public void Operation_catalog_round_trips_and_operation_free_catalogs_are_unchanged()
    {
        var operations = Load("operations-catalog.json");
        var catalog = operations.Deserialize<ProviderCatalog>(MoavJson.Options)!;
        var written = JsonSerializer.SerializeToElement(catalog, MoavJson.Options).GetProperty("operations");
        Assert.Equal(catalog.Operations!.Count, written.GetArrayLength());
        var first = written[1];
        Assert.True(JsonElement.DeepEquals(operations.GetProperty("operations")[1], first), first.GetRawText());

        var existing = JsonSerializer.Deserialize<ProviderCatalog>(Fixture.Read("catalog.json"), MoavJson.Options)!;
        Assert.Null(existing.Operations);
        Assert.False(JsonSerializer.SerializeToElement(existing, MoavJson.Options).TryGetProperty("operations", out _));
    }

    [Fact]
    public void Operation_descriptors_and_results_own_their_values()
    {
        var names = new List<string> { "simulation" };
        var policy = new OperationTargetPolicy(OperationTargetRequirement.None, names);
        var operations = new List<OperationDescriptor>
        {
            new("example.source", "example.run", 1, "Run", "sample", names, new("example.in", 1), new("example.out", 1),
                policy, new(1, 2, 3), false, false),
        };
        var catalog = new ProviderCatalog("r1", [], [], [], [], [], operations);
        var manifest = new CatalogManifest("1.0", "r1", "example.adapter", [], [], [], [], null, operations);

        names.Add("mutated");
        operations.Clear();

        Assert.Equal(["simulation"], Assert.Single(catalog.Operations!).Capabilities);
        Assert.Equal(["simulation"], Assert.Single(manifest.Operations!).Target.EntityTypes);

        OperationResult result;
        OperationInvocation invocation;
        using (var document = JsonDocument.Parse("""{"a":1}"""))
        {
            result = OperationResult.Success(document.RootElement);
            invocation = new("req-1", "example.source", "example.run", 1, null, document.RootElement);
        }

        Assert.Equal(1, result.Output!.Value.GetProperty("a").GetInt32());
        Assert.Equal(1, invocation.Input.GetProperty("a").GetInt32());
        Assert.Throws<ArgumentException>(() => OperationResult.Success(default));
    }
}
