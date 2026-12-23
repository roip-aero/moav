using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.OpenApi;
using Microsoft.OpenApi;
using Moav.Contracts.Observations;
using Moav.Contracts.Quality;

namespace Moav.Gateway.Api;

/// <summary>Describes the converters and null omission policy applied by MoavJson.</summary>
internal static class WireSchema
{
    // ASP.NET wraps nullable references in oneOf after schema transformers have run.
    public static Task FinalizeAsync(OpenApiDocument document, OpenApiDocumentTransformerContext context, CancellationToken cancellationToken)
    {
        foreach (var schema in document.Components!.Schemas!.Values)
        {
            if (schema.Properties is not { } properties)
            {
                continue;
            }

            foreach (var (name, field) in properties)
            {
                if (field.OneOf is [{ Type: JsonSchemaType.Null }, OpenApiSchemaReference value])
                {
                    properties[name] = value;
                }
            }
        }

        return Task.CompletedTask;
    }

    public static Task TransformAsync(OpenApiSchema schema, OpenApiSchemaTransformerContext context, CancellationToken cancellationToken)
    {
        var info = context.JsonTypeInfo;
        var type = Nullable.GetUnderlyingType(info.Type) ?? info.Type;
        if (type == typeof(long) || type == typeof(ulong) || type == typeof(decimal))
        {
            schema.Type = JsonSchemaType.String;
            schema.Format = null;
        }
        else if (type == typeof(DateTimeOffset))
        {
            schema.Type = JsonSchemaType.String;
            schema.Format = "date-time";
        }
        else if (type == typeof(ObservationFlags))
        {
            schema.Type = JsonSchemaType.Array;
            schema.Items = new OpenApiSchema
            {
                Type = JsonSchemaType.String,
                Enum = [.. Enum.GetValues<ObservationFlags>().Where(flag => flag != ObservationFlags.None)
                    .Select(flag => JsonValue.Create(JsonNamingPolicy.CamelCase.ConvertName(flag.ToString())))],
            };
        }

        if (schema.Properties is { } properties)
        {
            foreach (var property in info.Properties.Where(p => p.IsGetNullable))
            {
                schema.Required?.Remove(property.Name);
                if (properties.TryGetValue(property.Name, out var child) && child is OpenApiSchema field)
                {
                    field.Type &= ~JsonSchemaType.Null;
                }
            }

            if (type == typeof(SignalObservation))
            {
                properties["value"] = new OpenApiSchema
                {
                    Description = "Dynamic JSON by descriptor. int64, uint64 and decimal use strings. Explicit null is preserved, absent values are omitted.",
                };
            }
            else if (type == typeof(ProblemDetails))
            {
                properties["code"] = new OpenApiSchema { Type = JsonSchemaType.String };
                properties["traceId"] = new OpenApiSchema { Type = JsonSchemaType.String };
                properties["errors"] = new OpenApiSchema();
                schema.AdditionalProperties = new OpenApiSchema();
            }
        }

        return Task.CompletedTask;
    }
}
