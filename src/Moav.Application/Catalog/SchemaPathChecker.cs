using System.Text.Json;
using Moav.Contracts.Catalog;
using Moav.Contracts.Serialization;
using Moav.Domain.Extraction;

namespace Moav.Application.Catalog;

/// <summary>
/// Resolves a signal's JSON Pointer against the owning report's JSON Schema at catalog load and proves impossible or
/// type-incompatible paths. It walks <c>properties</c>, <c>additionalProperties</c>, <c>items</c>/<c>prefixItems</c> and
/// catalog-local <c>$ref</c>. Only what can be proven is rejected: where a combinator (<c>anyOf</c>/<c>oneOf</c>) or an
/// unsupported keyword leaves the outcome undecided, the path is accepted and runtime validation remains the guard.
/// </summary>
internal static class SchemaPathChecker
{
    private const int MaxSteps = 64;

    /// <summary>Checks a value path against the logical type of <paramref name="descriptor"/>. Returns null when compatible, otherwise the reason.</summary>
    public static string? CheckValue(JsonElement root, JsonPointer pointer, SignalDescriptor descriptor)
    {
        ArgumentNullException.ThrowIfNull(pointer);
        ArgumentNullException.ThrowIfNull(descriptor);
        return Walk(root, root, pointer.Tokens, 0, 0, node => CheckLogicalType(node, descriptor));
    }

    /// <summary>Checks that a timestamp path resolves to a string. Returns null when compatible, otherwise the reason.</summary>
    public static string? CheckTimestamp(JsonElement root, JsonPointer pointer)
    {
        ArgumentNullException.ThrowIfNull(pointer);
        return Walk(root, root, pointer.Tokens, 0, 0, node =>
            Types(node) is { } types && !types.Contains("string") ? $"resolves to {Describe(types)}, not a timestamp string" : null);
    }

    private static string? Walk(JsonElement root, JsonElement node, IReadOnlyList<string> tokens, int index, int steps, Func<JsonElement, string?> terminal)
    {
        if (steps > MaxSteps)
        {
            return null; // Too deep (e.g. recursive $ref): undecided, accept.
        }

        switch (node.ValueKind)
        {
            case JsonValueKind.True:
                return null;
            case JsonValueKind.False:
                return "the schema forbids any value at " + Location(tokens, index);
            case JsonValueKind.Object:
                break;
            default:
                return null;
        }

        // Conjunctive parts ($ref alongside siblings, allOf): any provable failure fails the path.
        if (node.TryGetProperty("$ref", out var reference) && reference.ValueKind == JsonValueKind.String &&
            TryResolveLocal(root, reference.GetString()!, out var target) &&
            Walk(root, target, tokens, index, steps + 1, terminal) is { } refError)
        {
            return refError;
        }

        if (node.TryGetProperty("allOf", out var allOf) && allOf.ValueKind == JsonValueKind.Array)
        {
            foreach (var part in allOf.EnumerateArray())
            {
                if (Walk(root, part, tokens, index, steps + 1, terminal) is { } error)
                {
                    return error;
                }
            }
        }

        // Disjunctive parts: the path fails only when every alternative provably fails.
        foreach (var keyword in (ReadOnlySpan<string>)["anyOf", "oneOf"])
        {
            if (node.TryGetProperty(keyword, out var alternatives) && alternatives.ValueKind == JsonValueKind.Array && alternatives.GetArrayLength() > 0)
            {
                string? first = null;
                var anyAccepted = false;
                foreach (var alternative in alternatives.EnumerateArray())
                {
                    var error = Walk(root, alternative, tokens, index, steps + 1, terminal);
                    anyAccepted |= error is null;
                    first ??= error;
                }

                if (!anyAccepted)
                {
                    return first;
                }
            }
        }

        return index == tokens.Count ? terminal(node) : Step(root, node, tokens, index, steps, terminal);
    }

    private static string? Step(JsonElement root, JsonElement node, IReadOnlyList<string> tokens, int index, int steps, Func<JsonElement, string?> terminal)
    {
        var types = Types(node);
        var asObject = types is null || types.Contains("object");
        var asArray = types is null || types.Contains("array");
        if (!asObject && !asArray)
        {
            return $"{Location(tokens, index)} is {Describe(types!)}, so '{tokens[index]}' cannot be resolved below it";
        }

        string? objectError = null;
        if (asObject)
        {
            objectError = StepObject(root, node, tokens, index, steps, terminal);
            if (objectError is null)
            {
                return null;
            }
        }

        string? arrayError = null;
        if (asArray)
        {
            arrayError = StepArray(root, node, tokens, index, steps, terminal);
            if (arrayError is null)
            {
                return null;
            }
        }

        // Without a declared type both interpretations were tried; report the one that matches the schema's evident shape.
        return objectError is not null && (!asArray || HasObjectKeywords(node)) ? objectError : arrayError ?? objectError;
    }

    private static string? StepObject(JsonElement root, JsonElement node, IReadOnlyList<string> tokens, int index, int steps, Func<JsonElement, string?> terminal)
    {
        var token = tokens[index];
        if (node.TryGetProperty("properties", out var properties) && properties.ValueKind == JsonValueKind.Object &&
            properties.TryGetProperty(token, out var property))
        {
            return Walk(root, property, tokens, index + 1, steps + 1, terminal);
        }

        if (node.TryGetProperty("patternProperties", out var patterns) && patterns.ValueKind == JsonValueKind.Object &&
            patterns.EnumerateObject().Any())
        {
            return null; // Pattern matching is not evaluated at load: undecided, accept.
        }

        if (node.TryGetProperty("additionalProperties", out var additional))
        {
            return additional.ValueKind == JsonValueKind.False
                ? $"property '{token}' at {Location(tokens, index)} is not declared and additionalProperties is false"
                : Walk(root, additional, tokens, index + 1, steps + 1, terminal);
        }

        return null;
    }

    private static string? StepArray(JsonElement root, JsonElement node, IReadOnlyList<string> tokens, int index, int steps, Func<JsonElement, string?> terminal)
    {
        var token = tokens[index];
        if (!TryParseIndex(token, out var position))
        {
            return $"'{token}' at {Location(tokens, index)} is not a fixed array index";
        }

        var prefixCount = 0;
        if (node.TryGetProperty("prefixItems", out var prefix) && prefix.ValueKind == JsonValueKind.Array)
        {
            prefixCount = prefix.GetArrayLength();
            if (position < prefixCount)
            {
                return Walk(root, prefix[position], tokens, index + 1, steps + 1, terminal);
            }
        }

        if (node.TryGetProperty("items", out var items))
        {
            return items.ValueKind == JsonValueKind.False
                ? $"index {position} at {Location(tokens, index)} is outside the {prefixCount} fixed prefixItems and items is false"
                : Walk(root, items, tokens, index + 1, steps + 1, terminal);
        }

        return null;
    }

    private static string? CheckLogicalType(JsonElement node, SignalDescriptor descriptor)
    {
        var types = Types(node);
        string[] compatible = descriptor.ValueType switch
        {
            LogicalValueType.Int32 or LogicalValueType.Int64 or LogicalValueType.UInt32 or LogicalValueType.UInt64 => ["integer"],
            LogicalValueType.Float32 or LogicalValueType.Float64 => ["number", "integer"],
            LogicalValueType.Decimal => ["number", "integer", "string"],
            LogicalValueType.Boolean => ["boolean"],
            LogicalValueType.String or LogicalValueType.Enum or LogicalValueType.Timestamp => ["string"],
            LogicalValueType.Array => ["array"],
            LogicalValueType.Object => ["object"],
            _ => [],
        };

        if (types is not null && compatible.Length > 0 && !compatible.Any(types.Contains))
        {
            return $"the schema type {Describe(types)} is incompatible with logical type {JsonSerializer.Serialize(descriptor.ValueType, MoavJson.Options)}";
        }

        if (descriptor.ValueType == LogicalValueType.Enum && descriptor.EnumValues is { } declared &&
            node.TryGetProperty("enum", out var schemaEnum) && schemaEnum.ValueKind == JsonValueKind.Array)
        {
            var allowed = schemaEnum.EnumerateArray().Where(e => e.ValueKind == JsonValueKind.String).Select(e => e.GetString()).ToHashSet(StringComparer.Ordinal);
            var missing = declared.Where(v => !allowed.Contains(v)).ToList();
            if (missing.Count > 0)
            {
                return $"enumValues [{string.Join(", ", missing)}] are not allowed by the schema enum";
            }
        }

        return null;
    }

    /// <summary>Declared <c>type</c> keyword as a set, or null when absent.</summary>
    private static HashSet<string>? Types(JsonElement node)
    {
        if (node.ValueKind != JsonValueKind.Object || !node.TryGetProperty("type", out var type))
        {
            return null;
        }

        return type.ValueKind switch
        {
            JsonValueKind.String => [type.GetString()!],
            JsonValueKind.Array => type.EnumerateArray().Where(t => t.ValueKind == JsonValueKind.String).Select(t => t.GetString()!).ToHashSet(StringComparer.Ordinal),
            _ => null,
        };
    }

    private static bool HasObjectKeywords(JsonElement node) =>
        node.TryGetProperty("properties", out _) || node.TryGetProperty("additionalProperties", out _) || node.TryGetProperty("required", out _);

    private static bool TryResolveLocal(JsonElement root, string reference, out JsonElement target)
    {
        target = root;
        if (reference == "#")
        {
            return true;
        }

        if (!reference.StartsWith("#/", StringComparison.Ordinal) || !JsonPointer.TryParse(Uri.UnescapeDataString(reference[1..]), out var pointer))
        {
            return false; // Anchors and other forms are undecided here.
        }

        return pointer!.Resolve(root, out target) != PointerResolution.Absent;
    }

    private static bool TryParseIndex(string token, out int index)
    {
        index = -1;
        if (token.Length == 0 || token.Length > 9 || (token.Length > 1 && token[0] == '0') || !token.All(char.IsAsciiDigit))
        {
            return false;
        }

        index = int.Parse(token, global::System.Globalization.CultureInfo.InvariantCulture);
        return true;
    }

    private static string Location(IReadOnlyList<string> tokens, int index) =>
        index == 0 ? "the report root" : "'/" + string.Join('/', tokens.Take(index).Select(t => t.Replace("~", "~0", StringComparison.Ordinal).Replace("/", "~1", StringComparison.Ordinal))) + "'";

    private static string Describe(HashSet<string> types) => types.Count == 1 ? $"'{types.First()}'" : $"[{string.Join(", ", types.Order(StringComparer.Ordinal))}]";
}
