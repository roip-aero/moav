using System.Text.Json;
using Moav.Contracts.Serialization;
using Moav.Contracts.Subscriptions;
using Moav.Contracts.System;

namespace Moav.Client.Internal;

/// <summary>
/// Reads health bodies. The serializer alone would accept missing members, so required ones are checked first. Unknown
/// members, including components a later gateway adds, are ignored.
/// </summary>
internal static class HealthWire
{
    private static readonly string[] Origin = ["providerId", "connectivity", "activity", "changedAt"];

    public static SystemHealth Health(JsonElement body)
    {
        CheckHealth(body);
        return Read<SystemHealth>(body);
    }

    public static ProviderStatus Provider(JsonElement body)
    {
        CheckList(body, "sources", Origin);
        return Read<ProviderStatus>(body);
    }

    public static SystemDiagnostics Diagnostics(JsonElement body)
    {
        Require(Member(body, "gateway"), "accepted", "rejected", "duplicates", "identityConflicts", "outOfOrder", "duplicateWindowEvictions");
        CheckList(body, "sources", "providerId", "attempted", "suppressed", "emitted", "duplicate", "delayed", "malformed");
        return Read<SystemDiagnostics>(body);
    }

    public static SystemHealth Changed(JsonElement envelope)
    {
        Require(envelope, "gatewaySessionId", "generation", "subscriptionId", "health");
        CheckHealth(envelope.GetProperty("health"));
        return Read<HealthChanged>(envelope).Health;
    }

    private static void CheckHealth(JsonElement body)
    {
        Require(body, "status");
        Require(Member(body, "components"), "provider", "history", "requests");
        CheckList(body, "sources", Origin);
    }

    private static void CheckList(JsonElement body, string name, params string[] required)
    {
        var list = Member(body, name);
        if (list.ValueKind != JsonValueKind.Array)
        {
            throw Invalid($"'{name}' must be an array");
        }

        foreach (var item in list.EnumerateArray())
        {
            Require(item, required);
        }
    }

    private static void Require(JsonElement value, params string[] names)
    {
        foreach (var name in names)
        {
            Member(value, name);
        }
    }

    private static JsonElement Member(JsonElement value, string name) =>
        value.ValueKind == JsonValueKind.Object && value.TryGetProperty(name, out var member) && member.ValueKind != JsonValueKind.Null
            ? member
            : throw Invalid($"'{name}' is missing");

    private static T Read<T>(JsonElement body)
    {
        try
        {
            return body.Deserialize<T>(MoavJson.Options)!;
        }
        catch (JsonException ex)
        {
            throw new MoavConnectionException("The gateway returned an unreadable health body.", ex);
        }
    }

    private static MoavConnectionException Invalid(string problem) => new($"The gateway returned an invalid health body: {problem}.");
}
