using Microsoft.Extensions.Time.Testing;
using Moav.Provider.Conformance.Tests.Fakes;
using Moav.Provider.SyntheticUavA;

namespace Moav.Provider.Conformance.Tests.Harness;

internal static class Sources
{
    public static readonly DateTimeOffset Epoch = DateTimeOffset.UnixEpoch.AddYears(60);

    public static ControlledSource Fake(string kind, int seed = 17, DateTimeOffset? start = null) =>
        new(SourceProfile.For(kind), new FakeTimeProvider(start ?? Epoch), seed);

    public static ProviderRun Create(string kind, int seed = 17)
    {
        if (kind == "SyntheticUavA")
        {
            var clock = new FakeTimeProvider(Epoch);
            var real = new SyntheticUavAProvider(new SyntheticUavAOptions { Seed = seed }, clock);
            return new(real, real, real, real, _ =>
            {
                clock.Advance(real.Period);
                return Task.CompletedTask;
            }, 2);
        }

        var fake = Fake(kind, seed);
        return new(fake, fake, fake, fake, token => fake.StepAsync(token), 1);
    }
}
