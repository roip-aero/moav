namespace Moav.Contracts.Identity;

/// <summary>
/// Validation rules for Moav identifiers (contracts.md "Catalog").
/// Identifiers are immutable, case-sensitive, lowercase strings of letters, digits, dots and hyphens, at most 256 characters.
/// Namespaced identifiers (providers, reports, signals, schemas, operations) contain at least one dot.
/// Local identifiers (entities, sessions, observations) are scoped to their origin and need no namespace.
/// </summary>
public static class ResourceId
{
    /// <summary>Maximum identifier length in characters.</summary>
    public const int MaxLength = 256;

    /// <summary>Returns true when <paramref name="value"/> is a valid namespaced identifier such as <c>example.source</c>.</summary>
    public static bool IsValidNamespaced(string? value) => IsWellFormed(value) && value!.Contains('.', StringComparison.Ordinal);

    /// <summary>Returns true when <paramref name="value"/> is a valid local identifier such as <c>unit-1</c>.</summary>
    public static bool IsValidLocal(string? value) => IsWellFormed(value);

    /// <summary>Throws <see cref="ArgumentException"/> unless <paramref name="value"/> is a valid namespaced identifier.</summary>
    public static string EnsureNamespaced(string? value, string paramName) =>
        IsValidNamespaced(value) ? value! : throw new ArgumentException($"'{value}' is not a valid namespaced Moav identifier.", paramName);

    /// <summary>Throws <see cref="ArgumentException"/> unless <paramref name="value"/> is a valid local identifier.</summary>
    public static string EnsureLocal(string? value, string paramName) =>
        IsValidLocal(value) ? value! : throw new ArgumentException($"'{value}' is not a valid local Moav identifier.", paramName);

    private static bool IsWellFormed(string? value)
    {
        if (string.IsNullOrEmpty(value) || value.Length > MaxLength)
        {
            return false;
        }

        // Segments of [a-z0-9] separated by single '.' or '-'; no leading, trailing or doubled separators.
        var previousWasSeparator = true;
        foreach (var c in value)
        {
            var isSeparator = c is '.' or '-';
            var isAllowed = c is (>= 'a' and <= 'z') or (>= '0' and <= '9');
            if (isSeparator)
            {
                if (previousWasSeparator)
                {
                    return false;
                }
            }
            else if (!isAllowed)
            {
                return false;
            }

            previousWasSeparator = isSeparator;
        }

        return !previousWasSeparator;
    }
}
