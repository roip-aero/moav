using System.Collections.Immutable;
using System.Text.Json;

namespace Moav.Contracts.Serialization;

/// <summary>
/// Ownership helpers that make contract records immutable: collections are copied into immutable arrays and JSON payloads
/// are cloned, so callers can neither mutate a published value nor invalidate it by disposing a source document.
/// </summary>
public static class Snapshot
{
    /// <summary>Copies <paramref name="items"/> into an immutable list. Null becomes empty.</summary>
    public static IReadOnlyList<T> List<T>(IEnumerable<T>? items) => items switch
    {
        null => ImmutableArray<T>.Empty,
        ImmutableArray<T> array => array,
        _ => items.ToImmutableArray(),
    };

    /// <summary>Copies <paramref name="items"/> into an immutable list, preserving null.</summary>
    public static IReadOnlyList<T>? OptionalList<T>(IEnumerable<T>? items) => items is null ? null : List(items);

    /// <summary>Returns an independent copy of <paramref name="element"/> that outlives its source document.</summary>
    public static JsonElement Json(JsonElement element) => element.Clone();

    /// <summary>Returns an independent copy of <paramref name="element"/>, preserving null.</summary>
    public static JsonElement? OptionalJson(JsonElement? element) => element?.Clone();
}
