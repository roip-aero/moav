using Microsoft.Extensions.Time.Testing;
using Moav.Provider.Conformance.Tests.Fakes;
using Moav.Provider.Demo;
using Moav.Provider.SyntheticUavA;
using Moav.Provider.Testing;

namespace Moav.Provider.Conformance.Tests.Harness;

internal static class Sources
{
    public static readonly DateTimeOffset Epoch = DateTimeOffset.UnixEpoch.AddYears(60);

    /// <summary>Generous bound for one tick or read of a conformant source.</summary>
    public static readonly TimeSpan Limit = TimeSpan.FromSeconds(10);

    public static ControlledSource Fake(string kind, int seed = 17, DateTimeOffset? start = null) =>
        new(SourceProfile.For(kind), new FakeTimeProvider(start ?? Epoch), seed);

    /// <summary>A real provider seen through its ports. "SyntheticUavA" is source A in fixture mode.</summary>
    public static ProviderUnderTest Create(string kind, int seed = 17)
    {
        if (kind == "SyntheticUavA")
        {
            var clock = new FakeTimeProvider(Epoch);
            var fixture = new SyntheticUavAProvider(new SyntheticUavAOptions { Seed = seed }, clock);
            return new(fixture, fixture, fixture, fixture)
            {
                Advance = _ =>
                {
                    clock.Advance(fixture.Period);
                    return Task.CompletedTask;
                },
                ReportsPerTick = 2,
            };
        }

        var real = RealSource.Create(
            kind switch
            {
                "A" => DemoRole.UavA,
                "B" => DemoRole.UavB,
                "Station" => DemoRole.Station,
                _ => throw new ArgumentOutOfRangeException(nameof(kind)),
            },
            seed);
        return new(real.Source.Metadata, real.Source.Stream, real.Source.Lifecycle, real.Source.Health)
        {
            Advance = _ =>
            {
                real.Advance();
                return Task.CompletedTask;
            },
        };
    }
}
