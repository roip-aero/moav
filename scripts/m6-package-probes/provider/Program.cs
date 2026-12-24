using System.Text.Json;
using Moav.Probes.Provider;
using Moav.Provider.Testing;

var options = new ProviderConformanceOptions { Timeout = TimeSpan.FromSeconds(5) };
var conforming = await ProviderConformance.CheckAsync(() => Subject(ignoresStop: false), options);
var defective = await ProviderConformance.CheckStopBeforeStartAsync(Subject(ignoresStop: true), options);

// The defective provider must be reported, otherwise a pass above would prove nothing.
var codes = defective.Diagnostics.Select(diagnostic => diagnostic.Code).ToArray();
var passed = conforming.Diagnostics.Count == 0 && codes.Contains("lifecycle.stop.readPending");
Console.WriteLine(JsonSerializer.Serialize(new
{
    passed,
    diagnostics = conforming.Diagnostics.Select(d => $"{d.Code}: {d.Subject}: {d.Message}"),
    defectCodes = codes,
}));
return passed ? 0 : 1;

static ProviderUnderTest Subject(bool ignoresStop)
{
    var provider = new ControlledProvider(ignoresStop);
    return new ProviderUnderTest(provider, provider, provider, provider)
    {
        Advance = _ =>
        {
            provider.Produce();
            return Task.CompletedTask;
        },
    };
}
