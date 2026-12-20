using Moav.Contracts.Identity;

namespace Moav.Contracts.Tests;

public class ResourceIdTests
{
    [Theory]
    [InlineData("demo.uav-a")]
    [InlineData("a.overview")]
    [InlineData("b.review-score")]
    [InlineData("station.depth")]
    [InlineData("x1.y2.z3")]
    public void Namespaced_ids_are_lowercase_dotted_segments(string id) => Assert.True(ResourceId.IsValidNamespaced(id));

    [Theory]
    [InlineData("")]
    [InlineData("overview")]
    [InlineData("Demo.uav-a")]
    [InlineData("demo.UAV")]
    [InlineData(".demo")]
    [InlineData("demo.")]
    [InlineData("demo..a")]
    [InlineData("demo.-a")]
    [InlineData("demo_a.b")]
    [InlineData("demo a.b")]
    [InlineData("démo.a")]
    public void Malformed_namespaced_ids_are_rejected(string id) => Assert.False(ResourceId.IsValidNamespaced(id));

    [Fact]
    public void Ids_longer_than_256_characters_are_rejected()
    {
        var max = "a." + new string('b', ResourceId.MaxLength - 2);
        Assert.True(ResourceId.IsValidNamespaced(max));
        Assert.False(ResourceId.IsValidNamespaced(max + "c"));
    }

    [Theory]
    [InlineData("unit-a", true)]
    [InlineData("unit-a2", true)]
    [InlineData("run-7", true)]
    [InlineData("Unit-A", false)]
    [InlineData("unit_a", false)]
    [InlineData(null, false)]
    public void Local_ids_need_no_namespace(string? id, bool expected) => Assert.Equal(expected, ResourceId.IsValidLocal(id));

    [Fact]
    public void Ensure_methods_throw_with_parameter_name()
    {
        var ex = Assert.Throws<ArgumentException>(() => ResourceId.EnsureNamespaced("Bad", "providerId"));
        Assert.Equal("providerId", ex.ParamName);
        Assert.Throws<ArgumentException>(() => ResourceId.EnsureLocal("", "entityId"));
    }
}
