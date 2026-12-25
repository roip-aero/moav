using System.Text.Json;

namespace Moav.Provider.GroundStation;

/// <summary>IDs, bounds and input readers of the station's operations, declared in the embedded catalog.</summary>
internal static class StationOperations
{
    public const string Pause = "station.sim.pause";
    public const string Resume = "station.sim.resume";
    public const string Step = "station.sim.step";
    public const string Reset = "station.sim.reset";
    public const string Speed = "station.sim.speed";
    public const string Scenario = "station.sim.scenario";
    public const string Sample = "station.sim.sample";
    public const string Statistics = "station.sim.statistics";

    public const int MaximumStep = 100;
    public const int MaximumSample = 20;
    public const double MinimumSpeed = 0.1;
    public const double MaximumSpeed = 100;

    /// <summary>True when the input is an object with no members.</summary>
    public static bool IsEmpty(JsonElement input) =>
        input.ValueKind == JsonValueKind.Object && !input.EnumerateObject().Any();

    /// <summary>Reads the only member of <paramref name="input"/>.</summary>
    public static bool TryReadMember(JsonElement input, string name, out JsonElement value)
    {
        value = default;
        return input.ValueKind == JsonValueKind.Object && input.EnumerateObject().Count() == 1
            && input.TryGetProperty(name, out value);
    }

    public static bool TryReadCount(JsonElement input, int maximum, out int count)
    {
        count = 0;
        if (!TryReadMember(input, "count", out var value) || value.ValueKind != JsonValueKind.Number
            || !value.TryGetDecimal(out var number) || number < 1 || number > maximum || decimal.Truncate(number) != number)
        {
            return false;
        }

        count = (int)number;
        return true;
    }
}
