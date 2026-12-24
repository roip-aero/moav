using Moav.Contracts.Errors;
using Moav.Contracts.Requests;
using Moav.Provider.Abstractions;

namespace Moav.Application.Tests.Requests.Execution;

public sealed class OutcomeAndProgressTests
{
    [Fact]
    public async Task A_declared_null_result_succeeds_and_is_kept()
    {
        await using var harness = new ExecutionHarness();
        var (id, call) = await harness.StartAsync();

        call.Succeed("null");
        await harness.UntilStatusAsync(id, RequestStatus.Succeeded);

        var outcome = harness.Ledger[id].Detail.Outcome!;
        Assert.Equal(System.Text.Json.JsonValueKind.Null, outcome.Result!.Value.ValueKind);
        Assert.Null(outcome.Error);
    }

    [Theory]
    [InlineData("a.generate-sample", "null")]
    [InlineData("a.generate-sample", """{"samples":["x"]}""")]
    [InlineData("a.invalid-output", """{"ok":"no"}""")]
    public async Task Invalid_output_fails_with_an_uncertain_effect(string operation, string output)
    {
        await using var harness = new ExecutionHarness();
        var (id, call) = await harness.StartAsync(operation);

        call.Succeed(output);
        await harness.UntilStatusAsync(id, RequestStatus.Failed);

        var outcome = harness.Ledger[id].Detail.Outcome!;
        Assert.Equal(ErrorCodes.ProviderOutputInvalid, outcome.Error!.Code);
        Assert.True(outcome.EffectUncertain);
        Assert.Null(outcome.Result);
    }

    [Theory]
    [InlineData(1024 * 1024, RequestStatus.Succeeded)]
    [InlineData((1024 * 1024) + 1, RequestStatus.Failed)]
    public async Task Output_is_limited_to_one_mebibyte(int bytes, RequestStatus expected)
    {
        await using var harness = new ExecutionHarness();
        var (id, call) = await harness.StartAsync("a.generate-sample");

        // Whitespace counts toward the size and keeps the document schema-valid.
        const string Head = """{"samples":[""";
        call.Succeed(Head + new string(' ', bytes - Head.Length - 2) + "]}");

        await harness.UntilStatusAsync(id, expected);
    }

    [Fact]
    public async Task Provider_exceptions_become_bounded_failures()
    {
        await using var harness = new ExecutionHarness();
        var (id, call) = await harness.StartAsync();

        call.Completion.SetException(new InvalidOperationException("secret detail"));
        await harness.UntilStatusAsync(id, RequestStatus.Failed);

        var outcome = harness.Ledger[id].Detail.Outcome!;
        Assert.Equal(ErrorCodes.ProviderFailure, outcome.Error!.Code);
        Assert.DoesNotContain("secret", outcome.Error.Message, StringComparison.Ordinal);
        Assert.True(outcome.EffectUncertain);
        await harness.UntilIdleAsync();
    }

    [Fact]
    public async Task Reported_failures_are_truncated()
    {
        await using var harness = new ExecutionHarness();
        var (id, call) = await harness.StartAsync();

        call.Completion.SetResult(OperationResult.Failure(new string('C', 5_000), new string('m', 100_000)));
        await harness.UntilStatusAsync(id, RequestStatus.Failed);

        var error = harness.Ledger[id].Detail.Outcome!.Error!;
        Assert.Equal(128, error.Code.Length);
        Assert.Equal(1024, error.Message.Length);
    }

    [Fact]
    public async Task Progress_is_persisted_at_most_four_times_per_second()
    {
        await using var harness = new ExecutionHarness();
        var (id, call) = await harness.StartAsync("a.run-steps");
        var writes = () => harness.Ledger.Events(id).Where(e => e.Progress is not null).ToList();

        call.Progress.Report(new RequestProgress(1));
        await ExecutionHarness.UntilAsync(() => writes().Count == 1);

        // 100 reports over one second.
        for (var i = 1; i <= 100; i++)
        {
            call.Progress.Report(new RequestProgress(i));
            harness.Time.Advance(TimeSpan.FromMilliseconds(10));
            await Task.Delay(1, TestContext.Current.CancellationToken);
        }

        call.Succeed("""{"completedSteps":2}""");
        await harness.UntilStatusAsync(id, RequestStatus.Succeeded);

        var persisted = writes();
        Assert.InRange(persisted.Count, 2, 5);
        Assert.All(persisted, first =>
            Assert.InRange(persisted.Count(e => e.Timestamp >= first.Timestamp && e.Timestamp < first.Timestamp.AddSeconds(1)), 1, 4));
        Assert.Equal(100, harness.Ledger[id].Detail.Progress!.Percent);
        Assert.All(persisted, e => Assert.Contains(e, harness.Ledger.Published));
    }

    [Fact]
    public async Task The_latest_throttled_progress_is_persisted_when_its_interval_ends()
    {
        await using var harness = new ExecutionHarness();
        var (id, call) = await harness.StartAsync("a.run-steps");
        call.Progress.Report(new RequestProgress(10));
        await ExecutionHarness.UntilAsync(() => harness.Ledger[id].Detail.Progress?.Percent == 10);

        call.Progress.Report(new RequestProgress(20));
        call.Progress.Report(new RequestProgress(150, new string('s', 500), new string('m', 5_000)));
        Assert.Equal(10, harness.Ledger[id].Detail.Progress!.Percent);

        await ExecutionHarness.UntilAsync(() =>
        {
            harness.Time.Advance(TimeSpan.FromMilliseconds(50));
            return harness.Ledger[id].Detail.Progress!.Percent == 100;
        });
        var progress = harness.Ledger[id].Detail.Progress!;
        Assert.Equal(64, progress.Stage!.Length);
        Assert.Equal(256, progress.Message!.Length);
        Assert.Equal(2, harness.Ledger.Events(id).Count(e => e.Progress is not null));
    }

    [Fact]
    public async Task Progress_is_ignored_when_unsupported()
    {
        await using var harness = new ExecutionHarness();
        var (id, call) = await harness.StartAsync();

        call.Progress.Report(new RequestProgress(50));
        call.Succeed("null");
        await harness.UntilStatusAsync(id, RequestStatus.Succeeded);

        Assert.DoesNotContain(harness.Ledger.Events(id), e => e.Progress is not null);
    }
}
