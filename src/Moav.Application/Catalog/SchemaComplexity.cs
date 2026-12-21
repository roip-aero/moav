using System.Text.Json;

namespace Moav.Application.Catalog;

/// <summary>
/// Bounds the complexity of a report schema before it is prepared (contracts.md "Value semantics": bound nesting and
/// complexity). Subschemas applied at the same instance location (<c>$ref</c>, <c>allOf</c>, <c>anyOf</c>, <c>oneOf</c>,
/// <c>not</c>, <c>if</c>/<c>then</c>/<c>else</c>) form a graph; a cycle in it never terminates and a wide, repeated fan-out
/// (for example <c>allOf</c> of the same <c>$ref</c> twice, nested) multiplies validation work exponentially. Both are
/// rejected. Recursion through structural keywords (<c>properties</c>, <c>items</c>) consumes the instance and is allowed.
/// </summary>
internal static class SchemaComplexity
{
    /// <summary>Maximum number of subschema applications at one instance location.</summary>
    public const long MaxInPlaceExpansion = 1_000;

    /// <summary>Maximum depth of nested in-place applications.</summary>
    public const int MaxChainLength = 128;

    private static readonly string[] InPlaceSingle = ["not", "if", "then", "else"];
    private static readonly string[] InPlaceArrays = ["allOf", "anyOf", "oneOf"];
    private static readonly string[] StructuralSingle = ["items", "additionalProperties", "contains", "propertyNames"];
    private static readonly string[] StructuralMaps = ["properties", "patternProperties", "$defs", "definitions"];

    /// <summary>Returns null when the schema is within bounds, otherwise the reason.</summary>
    public static string? Check(JsonElement root)
    {
        var edges = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        Collect(root, string.Empty, root, edges);

        var expansion = new Dictionary<string, long>(StringComparer.Ordinal);
        var active = new HashSet<string>(StringComparer.Ordinal);
        foreach (var path in edges.Keys)
        {
            var result = Expand(path, edges, expansion, active, out var error);
            if (error is not null)
            {
                return error;
            }

            if (result > MaxInPlaceExpansion)
            {
                return $"{SchemaPathChecker.TooComplex}: '#{path}' applies more than {MaxInPlaceExpansion} subschemas at one location";
            }
        }

        return null;
    }

    private static long Expand(string path, Dictionary<string, List<string>> edges, Dictionary<string, long> expansion, HashSet<string> active, out string? error)
    {
        error = null;
        if (expansion.TryGetValue(path, out var known))
        {
            return known;
        }

        if (active.Count >= MaxChainLength)
        {
            error = $"{SchemaPathChecker.TooComplex}: '#{path}' is reached through more than {MaxChainLength} nested $ref or combinator applications";
            return 0;
        }

        if (!active.Add(path))
        {
            error = $"{SchemaPathChecker.TooComplex}: '#{path}' refers back to itself through $ref or combinators without consuming the instance";
            return 0;
        }

        long total = 1;
        foreach (var target in edges.GetValueOrDefault(path) ?? [])
        {
            total += Expand(target, edges, expansion, active, out error);
            if (error is not null)
            {
                return 0;
            }

            total = Math.Min(total, MaxInPlaceExpansion + 1); // Saturate: only "too many" matters.
        }

        active.Remove(path);
        expansion[path] = total;
        return total;
    }

    private static void Collect(JsonElement root, string path, JsonElement node, Dictionary<string, List<string>> edges)
    {
        if (node.ValueKind != JsonValueKind.Object || edges.ContainsKey(path))
        {
            return;
        }

        var inPlace = new List<string>();
        edges.Add(path, inPlace);

        if (node.TryGetProperty("$ref", out var reference) && reference.ValueKind == JsonValueKind.String &&
            reference.GetString() is { } text && (text == "#" || text.StartsWith("#/", StringComparison.Ordinal)) &&
            SchemaPathChecker.TryResolveLocal(root, text, out _))
        {
            inPlace.Add(Uri.UnescapeDataString(text[1..]));
        }

        foreach (var keyword in InPlaceSingle)
        {
            if (node.TryGetProperty(keyword, out var child))
            {
                inPlace.Add(Child(path, keyword));
                Collect(root, Child(path, keyword), child, edges);
            }
        }

        foreach (var keyword in InPlaceArrays)
        {
            if (node.TryGetProperty(keyword, out var children) && children.ValueKind == JsonValueKind.Array)
            {
                var i = 0;
                foreach (var child in children.EnumerateArray())
                {
                    var childPath = Child(Child(path, keyword), i++.ToString(System.Globalization.CultureInfo.InvariantCulture));
                    inPlace.Add(childPath);
                    Collect(root, childPath, child, edges);
                }
            }
        }

        foreach (var keyword in StructuralSingle)
        {
            if (node.TryGetProperty(keyword, out var child))
            {
                Collect(root, Child(path, keyword), child, edges);
            }
        }

        if (node.TryGetProperty("prefixItems", out var prefix) && prefix.ValueKind == JsonValueKind.Array)
        {
            var i = 0;
            foreach (var child in prefix.EnumerateArray())
            {
                Collect(root, Child(Child(path, "prefixItems"), i++.ToString(System.Globalization.CultureInfo.InvariantCulture)), child, edges);
            }
        }

        foreach (var keyword in StructuralMaps)
        {
            if (node.TryGetProperty(keyword, out var map) && map.ValueKind == JsonValueKind.Object)
            {
                foreach (var entry in map.EnumerateObject())
                {
                    Collect(root, Child(Child(path, keyword), entry.Name), entry.Value, edges);
                }
            }
        }
    }

    private static string Child(string path, string token) =>
        path + "/" + token.Replace("~", "~0", StringComparison.Ordinal).Replace("/", "~1", StringComparison.Ordinal);
}
