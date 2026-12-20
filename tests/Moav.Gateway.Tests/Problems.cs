using System.Net;
using System.Text.Json;
using Moav.Contracts.Errors;

namespace Moav.Gateway.Tests;

/// <summary>Assertions for RFC 9457 problem responses.</summary>
internal static class Problems
{
    public static async Task<JsonElement> AssertAsync(HttpResponseMessage response, HttpStatusCode status, string code)
    {
        Assert.Equal(status, response.StatusCode);
        Assert.Equal("application/problem+json", response.Content.Headers.ContentType?.MediaType);
        var text = await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);
        Assert.DoesNotContain("stack", text, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("   at ", text, StringComparison.Ordinal);
        using var document = JsonDocument.Parse(text);
        var root = document.RootElement.Clone();
        Assert.Equal((int)status, root.GetProperty("status").GetInt32());
        Assert.Equal(code, root.GetProperty(ProblemExtensions.Code).GetString());
        Assert.False(string.IsNullOrEmpty(root.GetProperty(ProblemExtensions.TraceId).GetString()));
        return root;
    }
}
