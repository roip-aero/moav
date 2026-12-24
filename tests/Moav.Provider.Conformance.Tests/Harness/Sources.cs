using Microsoft.Extensions.Time.Testing;
using Moav.Provider.Conformance.Tests.Fakes;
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

    public static ProviderUnderTest Create(string kind, int seed = 17)
    {
        if (kind == "SyntheticUavA")
        {
            var clock = new FakeTimeProvider(Epoch);
            var real = new SyntheticUavAProvider(new SyntheticUavAOptions { Seed = seed }, clock);
            return new(real, real, real, real)
            {
                Advance = _ =>
                {
                    clock.Advance(real.Period);
                    return Task.CompletedTask;
                },
                ReportsPerTick = 2,
            };
        }

        var fake = Fake(kind, seed);
        return new(fake, fake, fake, fake) { Advance = token => fake.StepAsync(token) };
    }
}
