using System.Text.Json;
using Moav.Application.Requests.Execution;
using Moav.Application.Tests.Requests.Admission;
using Moav.Application.Tests.Requests.Execution;
using Moav.Contracts.Errors;
using Moav.Contracts.Requests;
using Moav.Provider.Abstractions;

namespace Moav.Application.Tests.Requests.Outcomes;

public sealed class OutputDepthTests
{
    [Theory]
    [InlineData(32, RequestStatus.Succeeded)]
    [InlineData(33, RequestStatus.Failed)]
    [InlineData(257, RequestStatus.Failed)]
    public async Task Output_depth_is_bounded_even_with_an_open_schema(int depth, RequestStatus expected)
    {
        using var harness = new AdmissionHarness { Catalog = AdmissionHarness.Compile("{}") };
        var provider = new GatedExecutor();
        await using var dispatcher = new RequestDispatcher(harness.Ledger, harness.Catalog, provider,
            AdmissionHarness.Adapter, harness.Time, harness);
        var token = TestContext.Current.CancellationToken;
        var id = (await harness.SubmitAsync()).Request!.Detail.RequestId;
        await dispatcher.DispatchAsync(token);
        await ExecutionHarness.UntilAsync(() => provider.Calls.Count == 1);
        using var document = JsonDocument.Parse(new string('[', depth) + "0" + new string(']', depth),
            new JsonDocumentOptions { MaxDepth = depth });
        provider.For(id).Completion.SetResult(OperationResult.Success(document.RootElement));
        await ExecutionHarness.UntilAsync(() => dispatcher.ActiveExecutions == 0);

        var detail = (await harness.Ledger.GetAsync(id, token))!.Detail;
        Assert.Equal(expected, detail.Status);
        if (expected == RequestStatus.Failed)
        {
            Assert.Equal(ErrorCodes.ProviderOutputInvalid, detail.Outcome!.Error!.Code);
            Assert.True(detail.Outcome.EffectUncertain);
            Assert.Null(detail.Outcome.Result);
        }
    }
}
