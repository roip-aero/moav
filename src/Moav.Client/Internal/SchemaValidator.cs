using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Moav.Client.Internal;

/// <summary>
/// Validator for the closed JSON Schema Draft 2020-12 keyword set the gateway accepts in a catalog. It needs no code
/// generation, so consumers carry no compiler. It fails closed: an unknown keyword, dialect or reference is a compatibility
/// failure, never a silent pass, and evaluation is bounded. <c>format</c> is asserted as the gateway asserts it, see
/// <see cref="SchemaFormats"/>.
/// </summary>
internal static class SchemaValidator
{
    private const int MaxDepth = 256;
    private const int MaxSteps = 1_000_000;
    private static readonly TimeSpan PatternTimeout = TimeSpan.FromMilliseconds(100);

    /// <summary>Null when <paramref name="instance"/> conforms, otherwise the location and keyword of the first violation.</summary>
    public static string? Validate(JsonElement schema, JsonElement instance) => new Evaluation(schema).Apply(schema, instance, "#", 0);

    private sealed class Evaluation(JsonElement root)
    {
        private int steps;

        public string? Apply(JsonElement schema, JsonElement value, string at, int depth)
        {
            if (++steps > MaxSteps || depth > MaxDepth)
            {
                throw new MoavResourceException("Schema validation exceeded its evaluation budget.");
            }

            if (schema.ValueKind is JsonValueKind.True or JsonValueKind.False)
            {
                return schema.ValueKind == JsonValueKind.True ? null : at + ": no value is allowed";
            }

            if (schema.ValueKind != JsonValueKind.Object)
            {
                throw Unsupported("a schema must be an object or a boolean");
            }

            foreach (var keyword in schema.EnumerateObject())
            {
                if (Check(schema, keyword.Name, keyword.Value, value, at, depth) is { } error)
                {
                    return error;
                }
            }

            return null;
        }

        private string? Check(JsonElement schema, string name, JsonElement rule, JsonElement value, string at, int depth)
        {
            var kind = value.ValueKind;
            switch (name)
            {
                case "$id" or "$defs" or "$comment" or "title" or "description" or "default" or "examples" or "deprecated"
                    or "readOnly" or "writeOnly" or "then" or "else" or "minContains" or "maxContains":
                    return null;
                case "format":
                    return SchemaFormats.Matches(rule.GetString(), value) ? null : Fail(at, name);
                case "$schema":
                    return rule.ValueKind == JsonValueKind.String && rule.ValueEquals("https://json-schema.org/draft/2020-12/schema")
                        ? null
                        : throw Unsupported("unsupported dialect");
                case "$ref":
                    return Apply(Resolve(rule.GetString()), value, at, depth + 1);
                case "type":
                    var allowed = rule.ValueKind == JsonValueKind.Array
                        ? rule.EnumerateArray().Any(type => IsType(value, type.GetString()))
                        : IsType(value, rule.GetString());
                    return allowed ? null : Fail(at, name);
                case "enum":
                    return rule.EnumerateArray().Any(item => JsonElement.DeepEquals(item, value)) ? null : Fail(at, name);
                case "const":
                    return JsonElement.DeepEquals(rule, value) ? null : Fail(at, name);
                case "multipleOf":
                    return kind != JsonValueKind.Number || IsMultiple(value, rule) ? null : Fail(at, name);
                case "maximum":
                    return kind != JsonValueKind.Number || Compare(value, rule) <= 0 ? null : Fail(at, name);
                case "exclusiveMaximum":
                    return kind != JsonValueKind.Number || Compare(value, rule) < 0 ? null : Fail(at, name);
                case "minimum":
                    return kind != JsonValueKind.Number || Compare(value, rule) >= 0 ? null : Fail(at, name);
                case "exclusiveMinimum":
                    return kind != JsonValueKind.Number || Compare(value, rule) > 0 ? null : Fail(at, name);
                case "maxLength":
                    return kind != JsonValueKind.String || Length(value) <= Count(rule) ? null : Fail(at, name);
                case "minLength":
                    return kind != JsonValueKind.String || Length(value) >= Count(rule) ? null : Fail(at, name);
                case "pattern":
                    return kind != JsonValueKind.String || Matches(rule.GetString()!, value.GetString()!) ? null : Fail(at, name);
                case "maxItems":
                    return kind != JsonValueKind.Array || value.GetArrayLength() <= Count(rule) ? null : Fail(at, name);
                case "minItems":
                    return kind != JsonValueKind.Array || value.GetArrayLength() >= Count(rule) ? null : Fail(at, name);
                case "uniqueItems":
                    return kind != JsonValueKind.Array || rule.ValueKind != JsonValueKind.True || Unique(value) ? null : Fail(at, name);
                case "prefixItems":
                    if (kind == JsonValueKind.Array)
                    {
                        foreach (var (item, child) in value.EnumerateArray().Zip(rule.EnumerateArray()))
                        {
                            if (Apply(child, item, at + "/[]", depth + 1) is { } error)
                            {
                                return error;
                            }
                        }
                    }

                    return null;
                case "items":
                    if (kind == JsonValueKind.Array)
                    {
                        var skip = schema.TryGetProperty("prefixItems", out var prefix) ? prefix.GetArrayLength() : 0;
                        foreach (var item in value.EnumerateArray().Skip(skip))
                        {
                            if (Apply(rule, item, at + "/[]", depth + 1) is { } error)
                            {
                                return error;
                            }
                        }
                    }

                    return null;
                case "contains":
                    if (kind != JsonValueKind.Array)
                    {
                        return null;
                    }

                    var found = value.EnumerateArray().Count(item => Apply(rule, item, at + "/[]", depth + 1) is null);
                    var minimum = schema.TryGetProperty("minContains", out var least) ? Count(least) : 1;
                    var maximum = schema.TryGetProperty("maxContains", out var most) ? Count(most) : int.MaxValue;
                    return found >= minimum && found <= maximum ? null : Fail(at, name);
                case "maxProperties":
                    return kind != JsonValueKind.Object || value.EnumerateObject().Count() <= Count(rule) ? null : Fail(at, name);
                case "minProperties":
                    return kind != JsonValueKind.Object || value.EnumerateObject().Count() >= Count(rule) ? null : Fail(at, name);
                case "required":
                    return kind != JsonValueKind.Object || HasAll(value, rule) ? null : Fail(at, name);
                case "dependentRequired":
                    return kind != JsonValueKind.Object
                        || rule.EnumerateObject().All(entry => !value.TryGetProperty(entry.Name, out _) || HasAll(value, entry.Value))
                        ? null
                        : Fail(at, name);
                case "properties":
                    if (kind == JsonValueKind.Object)
                    {
                        foreach (var property in rule.EnumerateObject())
                        {
                            if (value.TryGetProperty(property.Name, out var child)
                                && Apply(property.Value, child, at + "/" + property.Name, depth + 1) is { } error)
                            {
                                return error;
                            }
                        }
                    }

                    return null;
                case "patternProperties":
                    if (kind == JsonValueKind.Object)
                    {
                        foreach (var pattern in rule.EnumerateObject())
                        {
                            foreach (var property in value.EnumerateObject())
                            {
                                if (Matches(pattern.Name, property.Name)
                                    && Apply(pattern.Value, property.Value, at + "/" + property.Name, depth + 1) is { } error)
                                {
                                    return error;
                                }
                            }
                        }
                    }

                    return null;
                case "additionalProperties":
                    if (kind == JsonValueKind.Object)
                    {
                        var declared = schema.TryGetProperty("properties", out var properties);
                        var patterned = schema.TryGetProperty("patternProperties", out var patterns);
                        foreach (var property in value.EnumerateObject())
                        {
                            if ((!declared || !properties.TryGetProperty(property.Name, out _))
                                && (!patterned || !patterns.EnumerateObject().Any(pattern => Matches(pattern.Name, property.Name)))
                                && Apply(rule, property.Value, at + "/" + property.Name, depth + 1) is { } error)
                            {
                                return error;
                            }
                        }
                    }

                    return null;
                case "propertyNames":
                    if (kind == JsonValueKind.Object)
                    {
                        foreach (var property in value.EnumerateObject())
                        {
                            if (Apply(rule, JsonSerializer.SerializeToElement(property.Name), at, depth + 1) is { } error)
                            {
                                return error;
                            }
                        }
                    }

                    return null;
                case "allOf":
                    return rule.EnumerateArray().Select(child => Apply(child, value, at, depth + 1)).FirstOrDefault(error => error is not null);
                case "anyOf":
                    return rule.EnumerateArray().Any(child => Apply(child, value, at, depth + 1) is null) ? null : Fail(at, name);
                case "oneOf":
                    return rule.EnumerateArray().Count(child => Apply(child, value, at, depth + 1) is null) == 1 ? null : Fail(at, name);
                case "not":
                    return Apply(rule, value, at, depth + 1) is null ? Fail(at, name) : null;
                case "if":
                    var branch = Apply(rule, value, at, depth + 1) is null ? "then" : "else";
                    return schema.TryGetProperty(branch, out var chosen) ? Apply(chosen, value, at, depth + 1) : null;
                default:
                    throw Unsupported($"unsupported keyword '{name}'");
            }
        }

        private JsonElement Resolve(string? reference)
        {
            if (reference == "#")
            {
                return root;
            }

            if (reference is null || !reference.StartsWith("#/", StringComparison.Ordinal))
            {
                throw Unsupported("only local references are supported");
            }

            return ObservationValidator.TryResolve(root, Uri.UnescapeDataString(reference[1..]), out var node)
                ? node
                : throw Unsupported($"unresolved reference '{reference}'");
        }

        // Pairwise comparison is quadratic, so it is charged against the same budget.
        private bool Unique(JsonElement array)
        {
            var seen = new List<JsonElement>();
            foreach (var item in array.EnumerateArray())
            {
                steps += seen.Count;
                if (steps > MaxSteps)
                {
                    throw new MoavResourceException("Schema validation exceeded its evaluation budget.");
                }

                if (seen.Any(other => JsonElement.DeepEquals(other, item)))
                {
                    return false;
                }

                seen.Add(item);
            }

            return true;
        }
    }

    private static string Fail(string at, string keyword) => $"{at}: violates '{keyword}'";

    private static MoavCompatibilityException Unsupported(string reason) => new($"The schema cannot be validated by this client: {reason}.");

    private static bool IsType(JsonElement value, string? type) => type switch
    {
        "null" => value.ValueKind == JsonValueKind.Null,
        "boolean" => value.ValueKind is JsonValueKind.True or JsonValueKind.False,
        "object" => value.ValueKind == JsonValueKind.Object,
        "array" => value.ValueKind == JsonValueKind.Array,
        "string" => value.ValueKind == JsonValueKind.String,
        "number" => value.ValueKind == JsonValueKind.Number,
        "integer" => value.ValueKind == JsonValueKind.Number
            && (value.TryGetDecimal(out var exact) ? decimal.Truncate(exact) == exact : double.IsInteger(value.GetDouble())),
        _ => throw Unsupported($"unknown type '{type}'"),
    };

    private static int Compare(JsonElement left, JsonElement right) =>
        left.TryGetDecimal(out var a) && right.TryGetDecimal(out var b) ? a.CompareTo(b) : left.GetDouble().CompareTo(right.GetDouble());

    private static bool IsMultiple(JsonElement value, JsonElement divisor)
    {
        if (value.TryGetDecimal(out var a) && divisor.TryGetDecimal(out var b) && b != 0)
        {
            return a % b == 0;
        }

        var quotient = value.GetDouble() / divisor.GetDouble();
        return double.IsFinite(quotient) && double.IsInteger(quotient);
    }

    private static int Count(JsonElement rule) => (int)Math.Min(rule.GetDouble(), int.MaxValue);

    private static int Length(JsonElement value)
    {
        var length = 0;
        foreach (var _ in value.GetString()!.EnumerateRunes())
        {
            length++;
        }

        return length;
    }

    private static bool Matches(string pattern, string text)
    {
        try
        {
            return Regex.IsMatch(text, EndAnchored(pattern), RegexOptions.ECMAScript, PatternTimeout);
        }
        catch (ArgumentException)
        {
            throw Unsupported($"unsupported pattern '{pattern}'");
        }
        catch (RegexMatchTimeoutException ex)
        {
            throw new MoavResourceException("Schema pattern evaluation timed out.", ex);
        }
    }

    // ECMA-262 '$' matches only at the very end; .NET's also matches before a final line feed.
    private static string EndAnchored(string pattern)
    {
        var result = new StringBuilder(pattern.Length);
        var inClass = false;
        for (var i = 0; i < pattern.Length; i++)
        {
            var c = pattern[i];
            if (c == '\\' && i + 1 < pattern.Length)
            {
                result.Append(c).Append(pattern[++i]);
                continue;
            }

            inClass = c == '[' || (inClass && c != ']');
            result.Append(c == '$' && !inClass ? "(?![\\s\\S])" : c.ToString());
        }

        return result.ToString();
    }

    private static bool HasAll(JsonElement value, JsonElement names) =>
        names.EnumerateArray().All(name => value.TryGetProperty(name.GetString()!, out _));
}
