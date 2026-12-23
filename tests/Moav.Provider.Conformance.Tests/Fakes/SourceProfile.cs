using System.Text.Json;
using Moav.Contracts.Catalog;
using Moav.Provider.Abstractions;

namespace Moav.Provider.Conformance.Tests.Fakes;

internal sealed record SourceProfile(
    string Origin, string Entity, string Report, string Count, string Nested, string State, string Items)
{
    public static SourceProfile For(string kind) => kind switch
    {
        "A" => new("demo.uav-a", "unit-a", "a.overview", "sampleLevel", "readings", "phase", "samples"),
        "B" => new("demo.uav-b", "unit-b", "b.inspection", "score", "summary", "phase", "samples"),
        "Station" => new("demo.station", "desk-1", "station.activity", "queueDepth", "views", "sessionState", "counters"),
        _ => throw new ArgumentOutOfRangeException(nameof(kind)),
    };

    private bool NestedCount => Count == "score";

    public ProviderCatalog Catalog()
    {
        var revision = $"{Report}-r1";
        var scalar = new { type = new[] { "integer", "null" } };
        var fields = new Dictionary<string, object>
        {
            ["available"] = new { type = "boolean" },
            [State] = new { type = "string", @enum = new[] { "idle", "busy" } },
            [Items] = new { type = "array", items = new { type = "integer" } },
        };
        if (NestedCount)
        {
            fields[Nested] = new { type = "object", required = new[] { Count }, properties = new { score = scalar } };
        }
        else
        {
            fields[Nested] = new { type = "object", required = new[] { "value" }, properties = new { value = new { type = "integer" } } };
            fields[Count] = scalar;
        }

        using var schema = JsonSerializer.SerializeToDocument(new Dictionary<string, object>
        {
            ["$schema"] = "https://json-schema.org/draft/2020-12/schema",
            ["type"] = "object",
            ["additionalProperties"] = false,
            ["required"] = fields.Keys,
            ["properties"] = fields,
        });

        SignalDescriptor Signal(string name, string path, LogicalValueType type, string? unit = null) =>
            new(Origin, $"{Report}.{name}", Report, path, type, name, unit, null,
                type == LogicalValueType.Enum ? ["idle", "busy"] : null, null, 1000, 5000, [Report], []);

        return new(revision, [new(Origin, Origin, revision, ["entities", "sourceTime", "sourceSession", "observationIdentity"])],
            [new(Origin, Entity, Entity)], [new(Origin, Report, Report, Report, 1, true, 1000, [Report], [])],
            [
                Signal("count", NestedCount ? $"/{Nested}/{Count}" : $"/{Count}", LogicalValueType.Int32, "count"),
                Signal("available", "/available", LogicalValueType.Boolean),
                Signal("state", $"/{State}", LogicalValueType.Enum),
                Signal("items", $"/{Items}", LogicalValueType.Array),
            ], [new(Report, 1, schema.RootElement)]);
    }

    public JsonDocument Payload(int value, Injection injection)
    {
        object? count = injection switch
        {
            Injection.Malformed => "invalid",
            Injection.Null => null,
            _ => value,
        };
        var data = new Dictionary<string, object?>
        {
            ["available"] = value % 2 == 0,
            [State] = value % 2 == 0 ? "idle" : "busy",
            [Items] = new[] { value, 0 },
            [Nested] = new { value },
        };
        if (NestedCount)
        {
            data[Nested] = new { score = count };
        }
        else
        {
            data[Count] = count;
        }

        return JsonSerializer.SerializeToDocument(data);
    }
}
