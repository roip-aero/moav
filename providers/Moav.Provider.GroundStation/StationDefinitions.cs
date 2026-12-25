using System.Text.Json;
using System.Text.Json.Serialization;
using Moav.Contracts.Serialization;
using Moav.Provider.Abstractions;

namespace Moav.Provider.GroundStation;

/// <summary>The embedded catalog and activity script of <c>synthetic/demo.station</c>.</summary>
internal static class StationDefinitions
{
    public const string ProviderId = "demo.station";
    public const string EntityId = "desk-1";
    public const string ReportId = "station.activity";

    private static readonly JsonSerializerOptions Strict =
        new(MoavJson.Options) { UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow };

    public static ProviderCatalog Catalog { get; } = Read<ProviderCatalog>("catalog.json");

    /// <summary>One report payload per script step.</summary>
    /// <remarks>Rewritten without the file's whitespace, so payloads do not depend on how the file is formatted.</remarks>
    public static IReadOnlyList<JsonElement> Script { get; } =
        [.. Read<ActivityScript>("script.json").Steps.Select(step => JsonSerializer.SerializeToElement(step))];

    private static T Read<T>(string name)
    {
        using var stream = typeof(StationDefinitions).Assembly.GetManifestResourceStream($"Moav.Provider.GroundStation.{name}")
            ?? throw new InvalidOperationException($"The embedded station definition '{name}' is missing.");
        return JsonSerializer.Deserialize<T>(stream, Strict)
            ?? throw new InvalidOperationException($"The embedded station definition '{name}' is empty.");
    }

    private sealed record ActivityScript(IReadOnlyList<JsonElement> Steps);
}
