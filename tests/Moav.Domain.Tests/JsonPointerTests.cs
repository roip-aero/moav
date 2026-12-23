using System.Text.Json;
using Moav.Domain.Extraction;

namespace Moav.Domain.Tests;

public class JsonPointerTests
{
    private static readonly JsonElement Doc = JsonDocument.Parse("""
        {"a":{"b":1,"n":null},"arr":[10,20,{"x":"y"}],"a/b":2,"m~n":3,"":4}
        """).RootElement.Clone();

    [Theory]
    [InlineData("/a/b", "1")]
    [InlineData("/arr/0", "10")]
    [InlineData("/arr/2/x", "\"y\"")]
    [InlineData("/a~1b", "2")]
    [InlineData("/m~0n", "3")]
    [InlineData("/", "4")]
    public void Resolves_present_values_including_escapes(string path, string expected)
    {
        Assert.Equal(PointerResolution.Present, JsonPointer.Parse(path).Resolve(Doc, out var value));
        Assert.Equal(expected, value.GetRawText());
    }

    [Fact]
    public void Explicit_null_is_distinct_from_absence()
    {
        Assert.Equal(PointerResolution.Null, JsonPointer.Parse("/a/n").Resolve(Doc, out _));
        Assert.Equal(PointerResolution.Absent, JsonPointer.Parse("/a/missing").Resolve(Doc, out _));
        Assert.Equal(PointerResolution.Absent, JsonPointer.Parse("/a/b/deeper").Resolve(Doc, out _));
    }

    [Theory]
    [InlineData("/arr/3")]
    [InlineData("/arr/-")]
    [InlineData("/arr/01")]
    [InlineData("/arr/-1")]
    [InlineData("/arr/x")]
    public void Array_indices_must_be_explicit_canonical_and_in_range(string path) =>
        Assert.Equal(PointerResolution.Absent, JsonPointer.Parse(path).Resolve(Doc, out _));

    [Theory]
    [InlineData("a/b")]
    [InlineData("/a~2")]
    [InlineData("/a~")]
    [InlineData("/arr/*")]
    [InlineData("/*/nested")]
    [InlineData(null)]
    public void Malformed_pointers_are_rejected(string? path) => Assert.False(JsonPointer.TryParse(path, out _));

    [Fact]
    public void Empty_pointer_is_the_whole_document()
    {
        Assert.True(JsonPointer.TryParse("", out var root));
        Assert.Empty(root!.Tokens);
    }
}
