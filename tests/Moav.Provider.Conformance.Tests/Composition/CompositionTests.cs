using Moav.Provider.Conformance.Tests.Fakes;
using Moav.Provider.Conformance.Tests.Harness;
using Moav.Provider.Demo;

namespace Moav.Provider.Conformance.Tests.Composition;

public sealed partial class CompositionTests
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    private static DemoSource Bind(DemoRole role, ControlledSource source) =>
        new(role, source, source, source, source);

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Requires_each_role_once(bool missing)
    {
        await using var a = Sources.Fake("A");
        await using var b = Sources.Fake("B");
        await using var station = Sources.Fake("Station");
        var inputs = new List<DemoSource> { Bind(DemoRole.UavA, a), Bind(DemoRole.UavB, b) };
        if (!missing)
        {
            inputs.Add(Bind(DemoRole.UavB, station));
        }

        Assert.Throws<ArgumentException>(() => new DemoProvider(inputs));
    }
}
