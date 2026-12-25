using System.Text.Json;
using Microsoft.Extensions.Time.Testing;
using Moav.Contracts.Requests;
using Moav.Provider.Abstractions;

namespace Moav.Provider.SyntheticUavA.Tests;

/// <summary>A started simulation-mode provider on manually controlled time.</summary>
internal sealed class SimulationHarness : IAsyncDisposable
{
    private IAsyncEnumerator<IncomingReport>? reader;
    private Task<bool>? pending;

    private SimulationHarness(int seed, int? interval, int capacity) =>
        Provider = new SyntheticUavAProvider(
            new SyntheticUavAOptions { Dataset = SyntheticUavADataset.Simulation, Seed = seed, IntervalMs = interval, BufferCapacity = capacity }, Clock);

    public FakeTimeProvider Clock { get; } = new(Harness.Epoch);

    public SyntheticUavAProvider Provider { get; }

    public SourceHealth Health => Provider.Current.Sources.Single();

    public SyntheticCounts Counts => Assert.Single(Provider.GetCounts());

    public static async Task<SimulationHarness> StartedAsync(int seed = 7, bool paused = false, int? interval = null, int capacity = 32)
    {
        var harness = new SimulationHarness(seed, interval, capacity);
        await harness.Provider.InitializeAsync(Harness.Token);
        await harness.Provider.StartAsync(Harness.Token);
        if (paused)
        {
            await harness.ControlAsync("pause");
        }

        return harness;
    }

    public Task<OperationResult> ExecuteAsync(string operationId, string input = "{}", string? entityId = null)
    {
        using var document = JsonDocument.Parse(input);
        return Provider.ExecuteAsync(
            new OperationInvocation("req", "demo.uav-a", operationId, 1, entityId, document.RootElement),
            new Progress<RequestProgress>(),
            Harness.Token);
    }

    /// <summary>Runs one <c>a.sim.*</c> operation and returns its output.</summary>
    public async Task<JsonElement> ControlAsync(string name, string input = "{}")
    {
        var result = await ExecuteAsync("a.sim." + name, input);
        Assert.Null(result.Error);
        return result.Output!.Value;
    }

    public Task ScenarioAsync(string name) => ControlAsync("scenario", $$"""{"scenario":"{{name}}"}""");

    public Task StepAsync(int count = 1) => ControlAsync("step", $$"""{"count":{{count}}}""");

    public Task<bool> MoveNext()
    {
        reader ??= Provider.ReadAsync(Harness.Token).GetAsyncEnumerator(Harness.Token);
        return pending ??= reader.MoveNextAsync().AsTask();
    }

    public async Task<IncomingReport> NextAsync()
    {
        var moved = await MoveNext().WaitAsync(Harness.Guard, Harness.Token);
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

    /// <summary>Waits until the producer has processed <paramref name="attempted"/> occurrences in total.</summary>
    public async Task ProcessedAsync(long attempted)
    {
        using var guard = new CancellationTokenSource(Harness.Guard);
        while (Counts.Attempted < attempted)
        {
            guard.Token.ThrowIfCancellationRequested();
            await Task.Delay(1, Harness.Token);
        }

        Assert.Equal(attempted, Counts.Attempted);
    }

    public async ValueTask DisposeAsync()
    {
        await Provider.DisposeAsync();
        if (reader is not null)
        {
            if (pending is not null)
            {
                await pending.WaitAsync(Harness.Guard, CancellationToken.None);
            }

            await reader.DisposeAsync();
        }
    }
}
