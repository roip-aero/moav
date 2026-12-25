using System.Text.Json;
using Microsoft.Extensions.Time.Testing;
using Moav.Provider.Abstractions;
using Moav.Provider.Demo;
using Moav.Provider.GroundStation;
using Moav.Provider.SyntheticUavA;
using Moav.Provider.SyntheticUavB;

namespace Moav.Provider.Conformance.Tests.Harness;

/// <summary>One real synthetic source on its own manual clock.</summary>
internal sealed class RealSource
{
    private RealSource(DemoSource source, FakeTimeProvider clock, TimeSpan period, string origin, string prefix)
    {
        Source = source;
        Clock = clock;
        Period = period;
        Origin = origin;
        Prefix = prefix;
    }

    public DemoSource Source { get; }

    public FakeTimeProvider Clock { get; }

    public TimeSpan Period { get; }

    public string Origin { get; }

    /// <summary>Operation ID prefix of the simulation controls.</summary>
    public string Prefix { get; }

    public void Advance() => Clock.Advance(Period);

    public static RealSource Create(DemoRole role, int seed = 17, int capacity = 32)
    {
        var clock = new FakeTimeProvider(Sources.Epoch);
        switch (role)
        {
            case DemoRole.UavA:
                var a = new SyntheticUavAProvider(
                    new SyntheticUavAOptions { Seed = seed, Dataset = SyntheticUavADataset.Simulation, BufferCapacity = capacity }, clock);
                return new(new(role, a, a, a, a), clock, a.Period, a.ProviderId, "a.sim.");
            case DemoRole.UavB:
                var b = new SyntheticUavBProvider(new SyntheticUavBOptions { Seed = seed, BufferCapacity = capacity }, clock);
                return new(new(role, b, b, b, b), clock, b.Period, b.ProviderId, "b.sim.");
            default:
                var station = new GroundStationProvider(new GroundStationOptions { BufferCapacity = capacity }, clock);
                return new(new(role, station, station, station, station), clock, station.Period, station.ProviderId, "station.sim.");
        }
    }

    public static OperationInvocation Invocation(string origin, string operationId, string input = "{}")
    {
        using var document = JsonDocument.Parse(input);
        return new("request-1", origin, operationId, 1, null, document.RootElement);
    }
}

/// <summary>The combined provider over the three real sources.</summary>
internal sealed class RealTrio : IAsyncDisposable
{
    public RealTrio(int capacity = 16, int sourceCapacity = 32, Func<DemoSource, DemoSource>? change = null)
    {
        All =
        [
            RealSource.Create(DemoRole.UavA, 17, sourceCapacity),
            RealSource.Create(DemoRole.UavB, 18, sourceCapacity),
            RealSource.Create(DemoRole.Station, capacity: sourceCapacity),
        ];
        Demo = new(All.Select(s => change?.Invoke(s.Source) ?? s.Source), capacity);
    }

    public RealSource[] All { get; }

    public RealSource A => All[0];

    public RealSource B => All[1];

    public RealSource Station => All[2];

    public DemoProvider Demo { get; }

    public void Advance()
    {
        foreach (var source in All)
        {
            source.Advance();
        }
    }

    public async Task<OperationResult> ExecuteAsync(RealSource source, string control, string input = "{}")
    {
        var result = await Demo.ExecuteAsync(
            RealSource.Invocation(source.Origin, source.Prefix + control, input),
            new Progress<Contracts.Requests.RequestProgress>(),
            TestContext.Current.CancellationToken);
        Assert.Null(result.Error);
        return result;
    }

    public async Task StartAsync()
    {
        await Demo.InitializeAsync(TestContext.Current.CancellationToken);
        await Demo.StartAsync(TestContext.Current.CancellationToken);
    }

    public ValueTask DisposeAsync() => Demo.DisposeAsync();
}
