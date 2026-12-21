using System.Text.RegularExpressions;

namespace Moav.Application.Catalog;

/// <summary>
/// JSON Schema regular expressions (<c>patternProperties</c> keys) evaluated at catalog load: .NET <see cref="Regex"/>
/// with <see cref="RegexOptions.ECMAScript"/> and a match timeout. A pattern that does not compile under these options is
/// unsupported and its schema is rejected, never silently treated as matching or not matching.
/// </summary>
internal static class SchemaPatterns
{
    /// <summary>Match timeout per evaluation.</summary>
    public static readonly TimeSpan MatchTimeout = TimeSpan.FromMilliseconds(100);

    /// <summary>Compiles <paramref name="pattern"/>; on failure returns false with the reason.</summary>
    public static bool TryCompile(string pattern, out Regex? regex, out string? error)
    {
        try
        {
            regex = new Regex(pattern, RegexOptions.ECMAScript, MatchTimeout);
            error = null;
            return true;
        }
        catch (ArgumentException ex)
        {
            regex = null;
            error = $"patternProperties pattern '{pattern}' is not supported: {ex.Message}";
            return false;
        }
    }

    /// <summary>
    /// Tests <paramref name="name"/> against <paramref name="regex"/> (unanchored, as JSON Schema requires). Returns null
    /// for a timeout.
    /// </summary>
    public static bool? IsMatch(Regex regex, string name)
    {
        try
        {
            return regex.IsMatch(name);
        }
        catch (RegexMatchTimeoutException)
        {
            return null;
        }
    }
}
