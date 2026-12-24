using System.Text.Json;
using Moav.Application.Requests.Abstractions;
using Moav.Application.Requests.Admission;
using Moav.Contracts.Errors;
using Moav.Contracts.Requests;

namespace Moav.Application.Tests.Requests.Admission;

public sealed class IdempotencyTests
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    public static TheoryData<string> VectorNames()
    {
        using var document = Vectors();
        return new(document.RootElement.GetProperty("vectors").EnumerateArray().Select(v => v.GetProperty("name").GetString()!));
    }

    [Theory]
    [MemberData(nameof(VectorNames))]
    public async Task SharedVectorsReplayOrConflict(string name)
    {
        using var document = Vectors();
        var vector = document.RootElement.GetProperty("vectors").EnumerateArray().Single(v => v.GetProperty("name").GetString() == name);
        using var harness = new AdmissionHarness();
        var first = await harness.SubmitAsync(document.RootElement.GetProperty("base").GetString()!);
        Assert.Null(first.Rejection);

        var second = await harness.SubmitAsync(vector.GetProperty("submission").GetString()!);

        if (vector.GetProperty("equivalent").GetBoolean())
        {
            Assert.True(second.Replayed);
            Assert.Equal(first.Request!.Detail.RequestId, second.Request!.Detail.RequestId);
        }
        else
        {
            Assert.Equal(AdmissionFailure.Conflict, second.Rejection!.Failure);
            Assert.Equal(ErrorCodes.IdempotencyKeyConflict, second.Rejection.Code);
        }

        Assert.Equal(1, await harness.CountAsync());
    }

    [Theory]
    [InlineData("12345678901234567890123", "12345678901234567890124", false)]
    [InlineData("0.1", "0.10000000000000000000001", false)]
    [InlineData("1e400", "10e399", true)]
    [InlineData("1e-400", "0", false)]
    [InlineData("-0", "0.000", true)]
    [InlineData("-5", "5", false)]
    [InlineData("120", "1.2E+2", true)]
    [InlineData("\"a\"", "\"\\u0061\"", true)]
    [InlineData("null", "0", false)]
    public async Task ValuesCompareExactly(string first, string second, bool equivalent)
    {
        using var harness = new AdmissionHarness();
        var accepted = await harness.SubmitAsync(WithInput(first));
        Assert.Null(accepted.Rejection);

        var again = await harness.SubmitAsync(WithInput(second));

        Assert.Equal(equivalent, again.Replayed);
        Assert.Equal(equivalent, again.Rejection is null);
    }

    [Fact]
    public async Task ExistingKeyResolvesBeforeAvailabilityAndCapacity()
    {
        using var harness = new AdmissionHarness(maximumPending: 1);
        var first = await harness.SubmitAsync();
        var full = await harness.SubmitAsync(s => s["idempotencyKey"] = "other");
        Assert.Equal(AdmissionFailure.Capacity, full.Rejection!.Failure);
        Assert.Equal(ErrorCodes.LimitExceeded, full.Rejection.Code);
        Assert.True((await harness.SubmitAsync()).Replayed);

        harness.Available = false;
        Assert.True((await harness.SubmitAsync()).Replayed);
        harness.Catalog = null;
        var replay = await harness.SubmitAsync();

        Assert.True(replay.Replayed);
        Assert.Equal(first.Request!.Detail.RequestId, replay.Request!.Detail.RequestId);
        Assert.Equal(1, await harness.CountAsync());
    }

    [Fact]
    public async Task ReplayReportsCurrentStatus()
    {
        using var harness = new AdmissionHarness();
        var first = await harness.SubmitAsync();
        await harness.Ledger.TransitionAsync(
            new RequestTransition(first.Request!.Detail.RequestId, 1, RequestStatus.Cancelled, harness.Time.GetUtcNow()), Token);

        var replay = await harness.SubmitAsync();

        Assert.True(replay.Replayed);
        Assert.Equal(RequestStatus.Cancelled, replay.Request!.Detail.Status);
        Assert.Equal(2, replay.Request.Detail.Revision);
    }

    [Fact]
    public async Task ConcurrentEquivalentSubmissionsShareOneRequest()
    {
        // Every caller misses the first lookup, so the ledger's transaction decides the race.
        using var barrier = new Barrier(8);
        using var harness = new AdmissionHarness(maximumPending: 1, wrap: store => new RacingStore(store, barrier));

        var outcomes = await Task.WhenAll(Enumerable.Range(0, 8).Select(_ => Task.Run(() => harness.SubmitAsync(), Token)));

        Assert.Single(outcomes.Select(o => o.Request!.Detail.RequestId).Distinct());
        Assert.Single(outcomes, o => !o.Replayed);
        Assert.Equal(1, await harness.CountAsync());
        Assert.Equal(1, harness.Signals);
        Assert.Single(harness.Notified);
    }

    private static string WithInput(string input) =>
        """{"providerId":"demo.uav-a","operationId":"a.generate-sample","operationVersion":1,"entityId":"unit-a","idempotencyKey":"k","input":""" +
        input + "}";

    private static JsonDocument Vectors() => JsonDocument.Parse(File.ReadAllText(AdmissionHarness.Fixture("fingerprints.json")));

    private sealed class RacingStore(IRequestAdmissionStore inner, Barrier barrier) : IRequestAdmissionStore
    {
        public async Task<StoredRequest?> FindByKeyAsync(string idempotencyKey, CancellationToken cancellationToken)
        {
            var found = await inner.FindByKeyAsync(idempotencyKey, cancellationToken);
            Assert.True(barrier.SignalAndWait(TimeSpan.FromSeconds(10), cancellationToken));
            return found;
        }

        public Task<AdmissionResult> AdmitAsync(NewRequest request, int maximumPending, CancellationToken cancellationToken) =>
            inner.AdmitAsync(request, maximumPending, cancellationToken);
    }
}
