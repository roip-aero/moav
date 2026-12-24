using System.Text.Json;
using Microsoft.Extensions.Time.Testing;
using Moav.Contracts.Errors;
using Moav.Contracts.Requests;
using Moav.Provider.Abstractions;

namespace Moav.Provider.SyntheticUavA.Tests;

public sealed class OperationTests
{
    private static readonly string CatalogPath = Path.Combine(AppContext.BaseDirectory, "fixtures", "requests", "operations-catalog.json");

    private static SyntheticUavAProvider Create(TimeProvider? time = null, int seed = SyntheticUavAOptions.DefaultSeed) =>
        new(new SyntheticUavAOptions { CatalogPath = CatalogPath, Seed = seed }, time);

    private static OperationInvocation Invocation(string operationId, string input, string? entityId = null, int version = 1)
    {
        using var document = JsonDocument.Parse(input);
        return new OperationInvocation("req-1", "demo.uav-a", operationId, version, entityId, document.RootElement);
    }

    private static Task<OperationResult> Run(SyntheticUavAProvider provider, OperationInvocation invocation) =>
        provider.ExecuteAsync(invocation, new Recorder(), Harness.Token);

    [Fact]
    public async Task The_override_selects_the_operation_catalog_and_the_default_stays_read_only()
    {
        await using var operations = Create();
        await using var standard = new SyntheticUavAProvider();

        Assert.Equal(["a.generate-sample", "a.run-steps", "a.fail", "a.invalid-output", "a.acknowledge"],
            (await operations.LoadCatalogAsync(Harness.Token)).Operations!.Select(o => o.Id));
        Assert.Null((await standard.LoadCatalogAsync(Harness.Token)).Operations);
        var refused = await Run(standard, Invocation("a.fail", "{}"));
        Assert.Equal(ErrorCodes.UnknownOperation, refused.Error!.Code);
    }

    [Fact]
    public async Task Success_is_deterministic_for_seed_target_and_input()
    {
        await using var first = Create(seed: 7);
        await using var second = Create(seed: 7);
        var invocation = Invocation("a.generate-sample", """{"count":5}""", "unit-a");

        var one = await Run(first, invocation);
        var two = await Run(second, invocation with { RequestId = "req-2" });

        Assert.Equal(5, one.Output!.Value.GetProperty("samples").GetArrayLength());
        Assert.True(JsonElement.DeepEquals(one.Output!.Value, two.Output!.Value));
    }

    [Theory]
    [InlineData("5.000000000000000000000000000000001")]
    [InlineData("4.999999999999999999999999999999999")]
    [InlineData("21e0")]
    [InlineData("1e99")]
    public async Task Count_must_be_exactly_integral_and_in_range(string count)
    {
        await using var provider = Create();
        var result = await Run(provider, Invocation("a.generate-sample", $$"""{"count":{{count}}}""", "unit-a"));
        Assert.Equal(ErrorCodes.InputSchemaInvalid, result.Error!.Code);
    }

    [Fact]
    public async Task Progress_follows_the_controlled_clock()
    {
        var time = new FakeTimeProvider();
        await using var provider = Create(time);
        var progress = new Recorder();

        var running = provider.ExecuteAsync(Invocation("a.run-steps", """{"steps":2,"stepMs":1000}"""), progress, Harness.Token);
        Assert.False(running.IsCompleted);
        Assert.Empty(progress.Reports);
        while (!running.IsCompleted)
        {
            time.Advance(TimeSpan.FromSeconds(1));
            await Task.Yield();
        }

        Assert.Equal([50, 100], progress.Reports.Select(p => p.Percent!.Value));
        Assert.Equal(2, (await running).Output!.Value.GetProperty("completedSteps").GetInt32());
    }

    [Fact]
    public async Task A_running_execution_confirms_cancellation()
    {
        await using var provider = Create(new FakeTimeProvider());
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(Harness.Token);

        var running = provider.ExecuteAsync(Invocation("a.run-steps", """{"steps":2,"stepMs":1000}"""), new Recorder(), cancellation.Token);
        await cancellation.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => running);
    }

    [Fact]
    public async Task Failure_invalid_output_and_null_output_are_selectable()
    {
        await using var provider = Create();

        var failure = await Run(provider, Invocation("a.fail", "{}"));
        var invalid = await Run(provider, Invocation("a.invalid-output", "{}"));
        var acknowledged = await Run(provider, Invocation("a.acknowledge", "{}"));

        Assert.Equal(ErrorCodes.ProviderFailure, failure.Error!.Code);
        Assert.Null(failure.Output);
        Assert.Equal(JsonValueKind.String, invalid.Output!.Value.GetProperty("ok").ValueKind);
        Assert.Equal(JsonValueKind.Null, acknowledged.Output!.Value.ValueKind);
        Assert.Null(acknowledged.Error);
    }

    [Theory]
    [InlineData("a.generate-sample", """{"count":21}""")]
    [InlineData("a.generate-sample", "null")]
    [InlineData("a.run-steps", """{"steps":1}""")]
    public async Task Unsupported_input_is_a_bounded_failure(string operationId, string input)
    {
        await using var provider = Create();

        var result = await Run(provider, Invocation(operationId, input));

        Assert.Equal(ErrorCodes.InputSchemaInvalid, result.Error!.Code);
    }

    [Fact]
    public async Task Unregistered_versions_and_released_providers_do_not_execute()
    {
        var provider = Create();
        var result = await Run(provider, Invocation("a.fail", "{}", version: 2));
        Assert.Equal(ErrorCodes.UnknownOperation, result.Error!.Code);

        await provider.DisposeAsync();

        await Assert.ThrowsAsync<ObjectDisposedException>(() => Run(provider, Invocation("a.fail", "{}")));
    }

    [Theory]
    [InlineData("\"id\": \"a.fail\"", "\"id\": \"a.run-script\"")]
    [InlineData("\"category\": \"sampling\",", "\"category\": \"sampling\", \"script\": \"sample.sh\",")]
    [InlineData("\"category\": \"sampling\",", "\"category\": \"sampling\", \"destination\": \"example.invalid\",")]
    [InlineData("\"category\": \"sampling\",", "\"category\": \"sampling\", \"ui\": { \"widget\": \"slider\" },")]
    [InlineData("\"requirement\": \"required\",", "\"requirement\": \"required\", \"label\": \"Unit\",")]
    public async Task Catalogs_outside_the_allowlist_are_refused(string original, string replacement)
    {
        var path = Path.GetTempFileName();
        try
        {
            var fixture = await File.ReadAllTextAsync(CatalogPath, Harness.Token);
            Assert.Contains(original, fixture, StringComparison.Ordinal);
            await File.WriteAllTextAsync(path, fixture.Replace(original, replacement, StringComparison.Ordinal), Harness.Token);

            var error = Record.Exception(() => new SyntheticUavAProvider(new SyntheticUavAOptions { CatalogPath = path }));

            Assert.True(error is JsonException or InvalidOperationException, error?.ToString() ?? "The catalog was accepted.");
        }
        finally
        {
            File.Delete(path);
        }
    }

    private sealed class Recorder : IProgress<RequestProgress>
    {
        public List<RequestProgress> Reports { get; } = [];

        public void Report(RequestProgress value)
        {
            lock (Reports)
            {
                Reports.Add(value);
            }
        }
    }
}
