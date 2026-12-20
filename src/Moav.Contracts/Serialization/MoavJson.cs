using System.Text.Json;
using System.Text.Json.Serialization;

namespace Moav.Contracts.Serialization;

/// <summary>
/// Shared JSON conventions for the gateway API and SDKs: camelCase properties, camelCase enum strings,
/// canonical UTC timestamps, omitted null properties (absence is explicit in the quality model), strict number handling.
/// </summary>
public static class MoavJson
{
    /// <summary>Read-only serializer options used by the gateway and the C# SDK.</summary>
    public static JsonSerializerOptions Options { get; } = Create();

    /// <summary>Applies Moav conventions to an existing options instance (for ASP.NET Core and SignalR configuration).</summary>
    public static void Configure(JsonSerializerOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        options.PropertyNamingPolicy = JsonNamingPolicy.CamelCase;
        options.DictionaryKeyPolicy = null;
        options.DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull;
        options.NumberHandling = JsonNumberHandling.Strict;
        options.RespectNullableAnnotations = true;
        options.Converters.Add(new UtcTimestampJsonConverter());
        options.Converters.Add(new ObservationFlagsJsonConverter());
        options.Converters.Add(new JsonStringEnumConverter(JsonNamingPolicy.CamelCase, allowIntegerValues: false));
    }

    private static JsonSerializerOptions Create()
    {
        var options = new JsonSerializerOptions(JsonSerializerDefaults.Web);
        Configure(options);
        options.MakeReadOnly(populateMissingResolver: true);
        return options;
    }
}
