using Moav.Contracts.Identity;

namespace Moav.Contracts.Tests;

public class StreamKeyTests
{
    [Fact]
    public void Equal_components_are_the_same_stream()
    {
        var a = StreamKey.Create("demo.uav-a", "unit-a", "a.level");
        var b = new StreamKey("demo.uav-a", "unit-a", "a.level");
        Assert.Equal(a, b);
        Assert.Equal(a.GetHashCode(), b.GetHashCode());
    }

    [Fact]
    public void Entities_of_one_provider_are_independent_streams()
    {
        Assert.NotEqual(new StreamKey("demo.uav-a", "unit-a", "a.level"), new StreamKey("demo.uav-a", "unit-a2", "a.level"));
        Assert.NotEqual(new StreamKey("demo.uav-a", "unit-a", "a.level"), new StreamKey("demo.uav-a", null, "a.level"));
    }

    [Fact]
    public void Same_local_entity_under_different_providers_is_a_different_stream()
    {
        Assert.NotEqual(new StreamKey("demo.uav-a", "unit-1", "x.level"), new StreamKey("demo.uav-b", "unit-1", "x.level"));
    }

    [Fact]
    public void Comparison_is_case_sensitive()
    {
        var lower = new StreamKey("demo.uav-a", "unit-a", "a.level");
        var upper = new StreamKey("demo.uav-a", "UNIT-A", "a.level");
        Assert.NotEqual(lower, upper);
        Assert.False(upper.IsValid);
    }

    [Fact]
    public void Create_validates_every_component()
    {
        Assert.Throws<ArgumentException>(() => StreamKey.Create("Demo", "unit-a", "a.level"));
        Assert.Throws<ArgumentException>(() => StreamKey.Create("demo.uav-a", "Unit A", "a.level"));
        Assert.Throws<ArgumentException>(() => StreamKey.Create("demo.uav-a", "unit-a", "level"));
        Assert.Equal("demo.uav-a/unit-a/a.level", StreamKey.Create("demo.uav-a", "unit-a", "a.level").ToString());
        Assert.Equal("demo.uav-a/a.level", StreamKey.Create("demo.uav-a", null, "a.level").ToString());
    }
}
