using System.Text.Json;
using Moav.Application.Ingestion;
using Moav.Contracts.Catalog;
using Moav.Contracts.Serialization;
using Moav.Domain.Extraction;

namespace Moav.Application.Catalog;

/// <summary>
/// Resolves a signal's JSON Pointer against the owning report's JSON Schema at catalog load and proves impossible or
/// type-incompatible paths (contracts.md "Value semantics": path cardinality, types, optionality, enum sets, nullability).
/// It walks <c>properties</c>, <c>patternProperties</c> (evaluated with <see cref="SchemaPatterns"/>),
/// <c>additionalProperties</c>, <c>prefixItems</c>/<c>items</c>/<c>maxItems</c>, catalog-local
/// <c>$ref</c> and the combinators. Only what can be proven is rejected: where a combinator (<c>anyOf</c>/<c>oneOf</c>) or
/// an unevaluated keyword leaves the outcome undecided, the path is accepted and runtime validation remains the guard.
/// </summary>
/// <remarks>
/// Resolution is bounded: every check has a budget of <see cref="MaxVisits"/> schema visits and <c>$ref</c> cycles that
/// never consume a path token are detected. A path that cannot be resolved within these bounds is rejected as too complex,
/// never accepted as undecided.
/// </remarks>
internal static class SchemaPathChecker
{
    /// <summary>Schema visits allowed for resolving one path.</summary>
    public const int MaxVisits = 10_000;

    /// <summary>Prefix of every complexity rejection.</summary>
    public const string TooComplex = "schema too complex";

    /// <summary>Checks a value path against the logical type of <paramref name="descriptor"/>. Returns null when compatible, otherwise the reason.</summary>
    public static string? CheckValue(JsonElement root, JsonPointer pointer, SignalDescriptor descriptor, int maxDepth = 32)
    {
        ArgumentNullException.ThrowIfNull(pointer);
        ArgumentNullException.ThrowIfNull(descriptor);
        return new Walker(root, pointer.Tokens, descriptor).Run(maxDepth);
    }

    /// <summary>Checks that a timestamp path resolves to a string. Returns null when compatible, otherwise the reason.</summary>
    public static string? CheckTimestamp(JsonElement root, JsonPointer pointer, int maxDepth = 32)
    {
        ArgumentNullException.ThrowIfNull(pointer);
        return new Walker(root, pointer.Tokens, null).Run(maxDepth);
    }

    /// <summary>Resolves a catalog-local reference (<c>#</c> or <c>#/...</c>) against <paramref name="root"/>.</summary>
    internal static bool TryResolveLocal(JsonElement root, string reference, out JsonElement target)
    {
        target = root;
        if (reference == "#")
        {
            return true;
        }

        if (!reference.StartsWith("#/", StringComparison.Ordinal) || !JsonPointer.TryParse(Uri.UnescapeDataString(reference[1..]), out var pointer))
        {
            return false;
        }

        return pointer!.Resolve(root, out target) != PointerResolution.Absent;
    }

    private static string? CheckLogicalType(JsonElement node, SignalDescriptor descriptor)
    {
        var types = Types(node);
        string[] compatible = descriptor.ValueType switch
        {
            LogicalValueType.Int32 or LogicalValueType.UInt32 => ["integer"],
            LogicalValueType.Float32 or LogicalValueType.Float64 => ["number", "integer"],

            // Precision-sensitive kinds travel as invariant decimal strings (contracts.md "Value semantics").
            LogicalValueType.Int64 or LogicalValueType.UInt64 or LogicalValueType.Decimal => ["string"],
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

    /// <summary>One bounded resolution of one path.</summary>
    private sealed class Walker(JsonElement root, IReadOnlyList<string> tokens, SignalDescriptor? descriptor)
    {
        private readonly HashSet<(string Reference, int Index)> activeReferences = [];
        private int visits;
        private string? complexity;

        private int depth;
        private string? enumMember;

        public string? Run(int maxDepth)
        {
            if (tokens.Count > maxDepth)
            {
                return $"path exceeds the maximum payload depth of {maxDepth}";
            }

            // Each member must have a viable path, but different members may use
            // different alternatives. Share the traversal budget across all members.
            if (descriptor is { ValueType: LogicalValueType.Enum, EnumValues: { Count: > 0 } members })
            {
                foreach (var member in members)
                {
                    enumMember = member;
                    if (Walk(root, 0) is { } error)
                    {
                        return complexity ?? $"enumValues [{member}] are not allowed by the schema enum: {error}";
                    }
                }

                return null;
            }

            var result = Walk(root, 0);
            return complexity ?? result;
        }

        private string? Walk(JsonElement node, int index)
        {
            // References and combinators can add stack frames without consuming tokens.
            if (depth >= SchemaComplexity.MaxChainLength)
            {
                return complexity = $"{TooComplex}: traversal depth exceeds {SchemaComplexity.MaxChainLength}";
            }

            depth++;
            var result = Visit(node, index);
            depth--;
            return result;
        }

        private string? Visit(JsonElement node, int index)
        {
            if (complexity is not null)
            {
                return complexity;
            }

            if (++visits > MaxVisits)
            {
                return complexity = $"{TooComplex}: resolving the path needs more than {MaxVisits} schema visits";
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
                TryResolveLocal(root, reference.GetString()!, out var target))
            {
                var key = (reference.GetString()!, index);
                if (!activeReferences.Add(key))
                {
                    return complexity = $"{TooComplex}: $ref '{key.Item1}' refers back to itself without reaching {Location(tokens, index)}";
                }

                var refError = Walk(target, index);
                activeReferences.Remove(key);
                if (refError is not null)
                {
                    return refError;
                }
            }

            if (node.TryGetProperty("allOf", out var allOf) && allOf.ValueKind == JsonValueKind.Array)
            {
                foreach (var part in allOf.EnumerateArray())
                {
                    if (Walk(part, index) is { } error)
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
                        var error = Walk(alternative, index);
                        if (complexity is not null)
                        {
                            return complexity;
                        }

                        anyAccepted |= error is null;
                        first ??= error;
                    }

                    if (!anyAccepted)
                    {
                        return first;
                    }
                }
            }

            if (node.TryGetProperty("const", out var constant) && !Allows(constant, index))
            {
                return $"const at {Location(tokens, index)} is incompatible with the path or its type";
            }

            if (node.TryGetProperty("enum", out var values) && values.ValueKind == JsonValueKind.Array &&
                !values.EnumerateArray().Any(value => Allows(value, index)))
            {
                return $"the path or its type is not allowed by the schema enum at {Location(tokens, index)}";
            }

            if (index < tokens.Count)
            {
                return Step(node, index);
            }

            if (descriptor is not null)
            {
                return CheckLogicalType(node, descriptor);
            }

            return Types(node) is { } types && !types.Contains("string") ? $"resolves to {Describe(types)}, not a timestamp string" : null;
        }

        private bool Allows(JsonElement value, int index)
        {
            for (; index < tokens.Count; index++)
            {
                var token = tokens[index];
                if (value.ValueKind == JsonValueKind.Array && TryParseIndex(token, out var position) && position < value.GetArrayLength())
                {
                    value = value[position];
                }
                else if (value.ValueKind != JsonValueKind.Object || !value.TryGetProperty(token, out value))
                {
                    return false;
                }
            }

            if (enumMember is not null)
            {
                return value.ValueKind == JsonValueKind.String && value.ValueEquals(enumMember);
            }

            if (descriptor is null)
            {
                return value.ValueKind == JsonValueKind.String && UtcTimestamp.TryParse(value.GetString(), out _);
            }

            // Schema numeric equality admits an integer wire representation even for 1.0 or 1e0.
            if (descriptor.ValueType is LogicalValueType.Int32 or LogicalValueType.UInt32 &&
                value.ValueKind == JsonValueKind.Number && value.TryGetDecimal(out var number))
            {
                return decimal.IsInteger(number) && (descriptor.ValueType == LogicalValueType.Int32
                    ? number is >= int.MinValue and <= int.MaxValue
                    : number is >= uint.MinValue and <= uint.MaxValue);
            }

            return SignalValueValidator.IsValid(descriptor, value);
        }

        private string? Step(JsonElement node, int index)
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
                objectError = StepObject(node, index);
                if (objectError is null || complexity is not null)
                {
                    return objectError;
                }
            }

            string? arrayError = null;
            if (asArray)
            {
                arrayError = StepArray(node, index);
                if (arrayError is null || complexity is not null)
                {
                    return arrayError;
                }
            }

            // Without a declared type both interpretations were tried; report the one that matches the schema's evident shape.
            return objectError is not null && (!asArray || HasObjectKeywords(node)) ? objectError : arrayError ?? objectError;
        }

        private string? StepObject(JsonElement node, int index)
        {
            // JSON Schema applies the declared property's schema and every matching patternProperties schema together;
            // additionalProperties applies only to a name that is neither declared nor matched by any pattern.
            var token = tokens[index];
            var applicable = new List<JsonElement>();
            var declared = false;
            if (node.TryGetProperty("properties", out var properties) && properties.ValueKind == JsonValueKind.Object &&
                properties.TryGetProperty(token, out var property))
            {
                applicable.Add(property);
                declared = true;
            }

            var hasPatterns = false;
            var matched = false;
            if (node.TryGetProperty("patternProperties", out var patterns) && patterns.ValueKind == JsonValueKind.Object)
            {
                foreach (var entry in patterns.EnumerateObject())
                {
                    hasPatterns = true;
                    if (!SchemaPatterns.TryCompile(entry.Name, out var regex, out var unsupported))
                    {
                        return complexity = unsupported;
                    }

                    switch (SchemaPatterns.IsMatch(regex!, token))
                    {
                        case null:
                            return complexity = $"{TooComplex}: patternProperties pattern '{entry.Name}' timed out on '{token}'";
                        case true:
                            applicable.Add(entry.Value);
                            matched = true;
                            break;
                    }
                }
            }

            if (!declared && !matched && node.TryGetProperty("additionalProperties", out var additional))
            {
                if (additional.ValueKind == JsonValueKind.False)
                {
                    return $"property '{token}' at {Location(tokens, index)} is not declared{(hasPatterns ? ", matches no patternProperties pattern" : string.Empty)} and additionalProperties is false";
                }

                applicable.Add(additional);
            }

            foreach (var schema in applicable)
            {
                if (Walk(schema, index + 1) is { } error)
                {
                    return error;
                }
            }

            return null;
        }

        private string? StepArray(JsonElement node, int index)
        {
            var token = tokens[index];
            if (!TryParseIndex(token, out var position))
            {
                return $"'{token}' at {Location(tokens, index)} is not a fixed array index";
            }

            // Cardinality: an element at this index needs at least position + 1 elements.
            if (node.TryGetProperty("maxItems", out var maxItems) && maxItems.ValueKind == JsonValueKind.Number &&
                maxItems.TryGetDecimal(out var max) && position >= max)
            {
                return $"index {position} at {Location(tokens, index)} exceeds maxItems {max}";
            }

            var prefixCount = 0;
            if (node.TryGetProperty("prefixItems", out var prefix) && prefix.ValueKind == JsonValueKind.Array)
            {
                prefixCount = prefix.GetArrayLength();

                // A preceding element that can never exist makes every later index unreachable.
                for (var i = 0; i < Math.Min(position, prefixCount); i++)
                {
                    var preceding = prefix[i];
                    while (preceding.ValueKind == JsonValueKind.Object &&
                        preceding.TryGetProperty("$ref", out var reference) && reference.ValueKind == JsonValueKind.String)
                    {
                        if (++visits > MaxVisits)
                        {
                            return complexity = $"{TooComplex}: resolving the path needs more than {MaxVisits} schema visits";
                        }

                        if (!TryResolveLocal(root, reference.GetString()!, out preceding))
                        {
                            break;
                        }
                    }

                    if (preceding.ValueKind == JsonValueKind.False)
                    {
                        return $"index {position} at {Location(tokens, index)} is unreachable because prefixItems {i} is false";
                    }
                }

                if (position < prefixCount)
                {
                    return Walk(prefix[position], index + 1);
                }
            }

            if (node.TryGetProperty("items", out var items))
            {
                return items.ValueKind == JsonValueKind.False
                    ? $"index {position} at {Location(tokens, index)} is outside the {prefixCount} fixed prefixItems and items is false"
                    : Walk(items, index + 1);
            }

            return null;
        }
    }
}
