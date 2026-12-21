using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Corvus.Json;
using CorvusSchema = Corvus.Json.Validator.JsonSchema;

namespace Moav.Application.Catalog;

/// <summary>
/// A prepared JSON Schema (Draft 2020-12 subset) for one report definition. Only catalog-local references are allowed and
/// nesting is bounded, so validation never reaches the network or file system.
/// </summary>
public sealed class ReportSchema
{
    private static readonly HashSet<string> UnsupportedKeywords = new(StringComparer.Ordinal)
    {
        "$anchor", "$dynamicRef", "$dynamicAnchor", "$recursiveRef", "$recursiveAnchor", "unevaluatedProperties", "unevaluatedItems",
        "contentSchema", "dependentSchemas",
    };

    // Corvus compiles generated validators with Roslyn at runtime; concurrent first use is not safe, so preparation is
    // serialized. It runs once per schema at catalog load, never on the ingestion path.
    private static readonly Lock PrepareLock = new();

    private readonly CorvusSchema schema;

    private ReportSchema(string schemaId, int version, CorvusSchema schema, JsonElement document)
    {
        SchemaId = schemaId;
        Document = document.Clone();
        Version = version;
        this.schema = schema;
    }

    /// <summary>Schema identity.</summary>
    public string SchemaId { get; }

    /// <summary>Schema version.</summary>
    public int Version { get; }

    /// <summary>The schema document, used to resolve signal paths at catalog load.</summary>
    internal JsonElement Document { get; }

    /// <summary>Validates and prepares <paramref name="document"/>. Errors are appended to <paramref name="errors"/>.</summary>
    public static ReportSchema? TryPrepare(string schemaId, int version, JsonElement document, int maxDepth, List<string> errors)
    {
        ArgumentNullException.ThrowIfNull(errors);
        var start = errors.Count;
        if (document.ValueKind != JsonValueKind.Object)
        {
            errors.Add($"Schema '{schemaId}' v{version} must be a JSON object.");
            return null;
        }

        Inspect(document, $"schema '{schemaId}' v{version}", 0, maxDepth, errors);
        if (errors.Count > start)
        {
            return null;
        }

        // Reference cycles and exponential fan-out are rejected before the schema is compiled or ever evaluated.
        if (SchemaComplexity.Check(document) is { } complexity)
        {
            errors.Add($"Schema '{schemaId}' v{version} is rejected: {complexity}.");
            return null;
        }

        try
        {
            CorvusSchema prepared;
            lock (PrepareLock)
            {
                // Corvus caches prepared validators by URI; the content hash keeps a changed schema with the same
                // identity from reusing a stale validator within one process.
                var text = document.GetRawText();
                var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text)));
                prepared = CorvusSchema.FromText(text, $"urn:moav:catalog-schema:{schemaId}:{version}:{hash}");
            }

            return new ReportSchema(schemaId, version, prepared, document);
        }
#pragma warning disable CA1031 // Any failure to compile a provider-supplied schema is a catalog error, reported with its message.
        catch (Exception ex)
#pragma warning restore CA1031
        {
            errors.Add($"Schema '{schemaId}' v{version} could not be prepared: {ex.Message}");
            return null;
        }
    }

    /// <summary>Validates <paramref name="data"/>. Returns null when valid, otherwise a bounded description of the first violation.</summary>
    public string? Validate(JsonElement data)
    {
        var result = schema.Validate(data, ValidationLevel.Detailed);
        if (result.IsValid)
        {
            return null;
        }

        var detail = result.Results.Where(r => !r.Valid).Select(r => r.Message).FirstOrDefault(m => !string.IsNullOrEmpty(m))
            ?? "Report does not conform to its schema.";
        return detail.Length <= 256 ? detail : detail[..256];
    }

    private static void Inspect(JsonElement node, string context, int depth, int maxDepth, List<string> errors)
    {
        if (depth > maxDepth)
        {
            errors.Add($"{context} exceeds the maximum nesting depth of {maxDepth}.");
            return;
        }

        switch (node.ValueKind)
        {
            case JsonValueKind.Object:
                foreach (var property in node.EnumerateObject())
                {
                    if (UnsupportedKeywords.Contains(property.Name))
                    {
                        errors.Add($"{context} uses unsupported keyword '{property.Name}'.");
                    }
                    else if (property.Name == "$ref")
                    {
                        var reference = property.Value.ValueKind == JsonValueKind.String ? property.Value.GetString() : null;
                        if (reference is null || !reference.StartsWith('#'))
                        {
                            errors.Add($"{context} has a non-local $ref.");
                        }
                        else if (reference != "#" && !reference.StartsWith("#/", StringComparison.Ordinal))
                        {
                            errors.Add($"{context} has an unsupported $ref; only '#' and '#/...' are allowed.");
                        }
                    }

                    Inspect(property.Value, context, depth + 1, maxDepth, errors);
                }

                break;
            case JsonValueKind.Array:
                foreach (var item in node.EnumerateArray())
                {
                    Inspect(item, context, depth + 1, maxDepth, errors);
                }

                break;
        }
    }
}
