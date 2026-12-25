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
        await using var trio = new RealTrio();
        var inputs = new List<DemoSource> { trio.A.Source, trio.B.Source };
        if (!missing)
        {
            inputs.Add(trio.Station.Source with { Role = DemoRole.UavB });
        }

        Assert.Throws<ArgumentException>(() => new DemoProvider(inputs));
    }
}
