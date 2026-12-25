using System.Text.Json;
using Microsoft.Extensions.Time.Testing;
using Moav.Application.Catalog;
using Moav.Contracts.Requests;
using Moav.Contracts.Serialization;
using Moav.Provider.Abstractions;

namespace Moav.Provider.SyntheticUavB.Tests;

/// <summary>A provider on manually controlled time plus its single reader, with hang guards.</summary>
internal sealed class Harness : IAsyncDisposable
{
    public static readonly TimeSpan Guard = TimeSpan.FromSeconds(10);

    public static readonly DateTimeOffset Epoch = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);

    private IAsyncEnumerator<IncomingReport>? reader;
    private Task<bool>? pending;

    public Harness(int seed = 7, int bufferCapacity = 32, DateTimeOffset? start = null, int? interval = null)
    {
        Clock = new FakeTimeProvider(start ?? Epoch);
        Provider = new SyntheticUavBProvider(new SyntheticUavBOptions { Seed = seed, BufferCapacity = bufferCapacity, IntervalMs = interval }, Clock);
    }

    public FakeTimeProvider Clock { get; }

    public SyntheticUavBProvider Provider { get; }

    public static CancellationToken Token => TestContext.Current.CancellationToken;

    public SourceHealth Health => Assert.Single(Provider.Current.Sources);

    public SyntheticCounts Counts => Assert.Single(Provider.GetCounts());

    public static async Task<Harness> StartedAsync(int seed = 7, int bufferCapacity = 32, DateTimeOffset? start = null, int? interval = null)
    {
        var harness = new Harness(seed, bufferCapacity, start, interval);
        await harness.Provider.InitializeAsync(Token);
        await harness.Provider.StartAsync(Token);
        return harness;
    }

    public Task<bool> MoveNext()
    {
        reader ??= Provider.ReadAsync(Token).GetAsyncEnumerator(Token);
        return pending ??= reader.MoveNextAsync().AsTask();
    }

    public async Task<IncomingReport> NextAsync()
    {
        var moved = await MoveNext().WaitAsync(Guard, Token);
        pending = null;
        Assert.True(moved, "The reader completed while a report was expected.");
        return reader!.Current;
    }

    public async Task<List<IncomingReport>> TakeAsync(int count)
    {
        var reports = new List<IncomingReport>(count);
        for (var i = 0; i < count; i++)
        {
            reports.Add(await NextAsync());
        }

        return reports;
    }

    public async Task<List<IncomingReport>> RunPeriodsAsync(int periods)
    {
        var reports = new List<IncomingReport>(periods);
        for (var i = 0; i < periods; i++)
        {
            Clock.Advance(Provider.Period);
            reports.Add(await NextAsync());
        }

        return reports;
    }

    public Task<OperationResult> RunAsync(string operationId, object? input = null) => Provider.ExecuteAsync(
        new OperationInvocation("request-1", Provider.ProviderId, operationId, 1, null,
            JsonSerializer.SerializeToElement(input ?? new { }, MoavJson.Options)),
        new Progress<RequestProgress>(),
        Token);

    /// <summary>Runs an operation, requires success and validates the output against the declared schema.</summary>
    public async Task<JsonElement> ControlAsync(string operationId, object? input = null)
    {
        var result = await RunAsync(operationId, input);
        Assert.Null(result.Error);
        var catalog = CatalogCompiler.Compile(await Provider.LoadCatalogAsync(Token), "test.adapter");
        Assert.True(catalog.TryGetOperation(Provider.ProviderId, operationId, out var plan));
        Assert.Null(plan.ValidateOutput(result.Output!.Value));
        return result.Output.Value;
    }

    /// <summary>Selects a scenario on a paused source, steps it and waits until every stepped event was attempted.</summary>
    public async Task StepScenarioAsync(string scenario, int steps, long attemptedAfter)
    {
        await ControlAsync("b.sim.scenario", new { scenario });
        await ControlAsync("b.sim.step", new { count = steps });
        await EventuallyAsync(() => Counts.Attempted >= attemptedAfter);
    }

    public static async Task EventuallyAsync(Func<bool> condition)
    {
        using var guard = CancellationTokenSource.CreateLinkedTokenSource(Token);
        guard.CancelAfter(Guard);
        while (!condition())
        {
            await Task.Delay(1, guard.Token);
        }
    }

    /// <summary>Everything that must be reproducible; the session ID is unique per session by design.</summary>
    public static string Describe(IncomingReport report) =>
        $"{report.EntityId}|{report.ObservationId}|{report.SourceTimestamp:O}|{report.Data.GetRawText()}";

    public async ValueTask DisposeAsync()
    {
        await Provider.DisposeAsync();
        if (reader is not null)
        {
            if (pending is not null)
            {
                await pending.WaitAsync(Guard, CancellationToken.None);
            }

            await reader.DisposeAsync();
        }
    }
}
