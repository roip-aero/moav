using System.Text.Json;

namespace Moav.Application.Catalog;

/// <summary>
/// Detects whether a schema explicitly names null: <c>type</c>, <c>const</c> or <c>enum</c>, directly or through
/// <c>allOf</c>, <c>anyOf</c>, <c>oneOf</c> or a local <c>$ref</c>. Validity itself is still decided by the prepared validator.
/// </summary>
internal static class NullDeclaration
{
    public static bool IsDeclared(JsonElement root)
    {
        // Schema complexity was bounded at preparation; the visit budget only bounds repeated references.
        var pending = new Stack<JsonElement>();
        pending.Push(root);
        for (var budget = SchemaComplexity.MaxInPlaceExpansion; budget > 0 && pending.TryPop(out var node); budget--)
        {
            if (node.ValueKind != JsonValueKind.Object)
            {
                continue;
            }

            if (node.TryGetProperty("type", out var type) && Contains(type, t => t.ValueKind == JsonValueKind.String && t.ValueEquals("null")))
            {
                return true;
            }

            if (node.TryGetProperty("const", out var constant) && constant.ValueKind == JsonValueKind.Null)
            {
                return true;
            }

            if (node.TryGetProperty("enum", out var values) && Contains(values, v => v.ValueKind == JsonValueKind.Null))
            {
                return true;
            }

            foreach (var keyword in (ReadOnlySpan<string>)["allOf", "anyOf", "oneOf"])
            {
                if (node.TryGetProperty(keyword, out var branches) && branches.ValueKind == JsonValueKind.Array)
                {
                    foreach (var branch in branches.EnumerateArray())
                    {
                        pending.Push(branch);
                    }
                }
            }

            if (node.TryGetProperty("$ref", out var reference) && reference.ValueKind == JsonValueKind.String &&
                SchemaPathChecker.TryResolveLocal(root, reference.GetString()!, out var target))
            {
                pending.Push(target);
            }
        }

        return false;
    }

    private static bool Contains(JsonElement value, Func<JsonElement, bool> match) =>
        value.ValueKind == JsonValueKind.Array ? value.EnumerateArray().Any(match) : match(value);
}
