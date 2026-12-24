using Moav.Application.Tests.Requests.Admission;
using Moav.Application.Tests.Requests.Execution;

namespace Moav.Application.Tests.Catalog;

public sealed class NullableCompositionTests
{
    [Theory]
    [InlineData("""{"allOf":[{"type":"null"}]}""", true)]
    [InlineData("""{"allOf":[{"oneOf":[{"$ref":"#/$defs/n"},{"type":"object"}]}],"$defs":{"n":{"allOf":[{"type":"null"}]}}}""", true)]
    [InlineData("""{"allOf":[{"type":["null","object"]},{"type":"object"}]}""", false)]
    public void Explicit_null_still_requires_the_whole_schema_to_match(string schema, bool valid)
    {
        var catalog = AdmissionHarness.Compile(schema);
        Assert.True(catalog.TryGetOperation("demo.uav-a", "a.generate-sample", out var plan));
        Assert.Equal(valid, plan.ValidateOutput(ExecutionHarness.Json("null")) is null);
    }
}
