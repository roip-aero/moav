using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Moav.Provider.Testing;

/// <summary>The subset of RFC 6901 that signal paths may use: non-root, no wildcard, canonical fixed array indices.</summary>
internal static partial class SignalPointer
{
    public static string[]? Parse(string? path)
    {
        if (path is not ['/', ..] || InvalidEscape().IsMatch(path))
        {
            return null;
        }

        var tokens = path[1..].Split('/');
        return tokens.Contains("*")
            ? null
            : [.. tokens.Select(t => t.Replace("~1", "/", StringComparison.Ordinal).Replace("~0", "~", StringComparison.Ordinal))];
    }

    /// <summary>The target value, or null when the path is unusable or the target is absent.</summary>
    public static JsonElement? Resolve(JsonElement document, string? path)
    {
        if (Parse(path) is not { } tokens)
        {
            return null;
        }

        var current = document;
        foreach (var token in tokens)
        {
            if (current.ValueKind == JsonValueKind.Object && current.TryGetProperty(token, out var child))
            {
                current = child;
            }
            else if (current.ValueKind == JsonValueKind.Array && Index().IsMatch(token) &&
                int.Parse(token, CultureInfo.InvariantCulture) is var index && index < current.GetArrayLength())
            {
                current = current[index];
            }
            else
            {
                return null;
            }
        }

        return current;
    }

    [GeneratedRegex("~(?![01])", RegexOptions.CultureInvariant)]
    private static partial Regex InvalidEscape();

    [GeneratedRegex(@"^(0|[1-9][0-9]{0,8})\z", RegexOptions.CultureInvariant)]
    private static partial Regex Index();
}
