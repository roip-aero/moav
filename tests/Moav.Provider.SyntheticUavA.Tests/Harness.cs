using System.Text.Json;
using Microsoft.Extensions.Time.Testing;
using Moav.Provider.Abstractions;

namespace Moav.Provider.SyntheticUavA.Tests;

/// <summary>A provider on manually controlled time plus a single reader with bounded hang guards.</summary>
internal sealed class Harness : IAsyncDisposable
{
    /// <summary>Hang guard only: every awaited operation is expected to complete without real time passing.</summary>
    public static readonly TimeSpan Guard = TimeSpan.FromSeconds(10);

    public static readonly DateTimeOffset Epoch = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);

    /// <summary>Fixture entities in catalog order (the production order within a slot).</summary>
    public static readonly string[] Entities = ["unit-a", "unit-a2"];

    private IAsyncEnumerator<IncomingReport>? reader;
    private Task<bool>? pending;

    public Harness(int seed = 7, int? intervalMs = null, int bufferCapacity = SyntheticUavAOptions.DefaultBufferCapacity)
    {
        Provider = new SyntheticUavAProvider(
            new SyntheticUavAOptions { Seed = seed, IntervalMs = intervalMs, BufferCapacity = bufferCapacity }, Clock);
    }

    public FakeTimeProvider Clock { get; } = new(Epoch);

    public SyntheticUavAProvider Provider { get; }

    public static CancellationToken Token => TestContext.Current.CancellationToken;

    public static async Task<Harness> StartedAsync(int seed = 7, int? intervalMs = null, int bufferCapacity = 32)
    {
        var harness = new Harness(seed, intervalMs, bufferCapacity);
        await harness.Provider.InitializeAsync(Token);
        await harness.Provider.StartAsync(Token);
        return harness;
    }

    /// <summary>Starts the single enumeration of <see cref="IReportSource.ReadAsync"/> with <paramref name="cancellationToken"/>.</summary>
    public void Open(CancellationToken? cancellationToken = null) =>
        reader = Provider.ReadAsync(cancellationToken ?? Token).GetAsyncEnumerator(Token);

    /// <summary>Starts (or returns the outstanding) MoveNextAsync without waiting for it.</summary>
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

    /// <summary>Advances by whole periods, reading every report each period produces (two per period).</summary>
    public async Task<List<IncomingReport>> RunPeriodsAsync(int periods)
    {
        var reports = new List<IncomingReport>(periods * 2);
        for (var i = 0; i < periods; i++)
        {
            Clock.Advance(Provider.Period);
            reports.AddRange(await TakeAsync(2));
        }

        return reports;
    }

    /// <summary>Asserts that the reader completes (no further report).</summary>
    public async Task AssertCompletedAsync()
    {
        var moved = await MoveNext().WaitAsync(Guard, Token);
        pending = null;
        Assert.False(moved, "The reader yielded a report while completion was expected.");
    }

    /// <summary>
    /// Comparable text of everything that must be reproducible. The source session ID is deliberately excluded: it is unique
    /// per start (random suffix) and is not deterministic content.
    /// </summary>
    public static string Describe(IncomingReport report) =>
        $"{report.EntityId}|{report.ObservationId}|{report.SourceTimestamp:O}|{JsonSerializer.Serialize(report.Data)}";

    /// <summary>Observation ID and source time of a report: its position in the fixed production order.</summary>
    public static (string? ObservationId, DateTimeOffset? SourceTimestamp) Slot(IncomingReport report) =>
        (report.ObservationId, report.SourceTimestamp);

    /// <summary>
    /// The fixed production order for <paramref name="count"/> slots from <paramref name="first"/>: every entity in catalog
    /// order per slot, source time on the period grid (1 s default period) from the session start at <see cref="Epoch"/>.
    /// </summary>
    public static IEnumerable<(string? ObservationId, DateTimeOffset? SourceTimestamp)> SlotOrder(int first, int count) =>
        Enumerable.Range(first, count).SelectMany(slot => Entities.Select(entity =>
            ((string?)$"{entity}-{slot}", (DateTimeOffset?)Epoch.AddSeconds(slot))));

    public async ValueTask DisposeAsync()
    {
        await Provider.DisposeAsync();
        if (reader is not null)
        {
            if (pending is not null)
            {
                try
                {
                    await pending.WaitAsync(Guard, CancellationToken.None);
                }
                catch (OperationCanceledException)
                {
                    // Expected when a test cancelled the read.
                }
            }

            await reader.DisposeAsync();
        }
    }
}
