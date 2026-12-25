using System.Text.Json;
using System.Text.Json.Nodes;
using Moav.Contracts.Catalog;

namespace Moav.Provider.SyntheticUavB;

/// <summary>The allowlisted, harmless simulation operations of source B, with their schemas and input readers.</summary>
internal static class SimulationOperations
{
    public const string Pause = "b.sim.pause";
    public const string Resume = "b.sim.resume";
    public const string Step = "b.sim.step";
    public const string Reset = "b.sim.reset";
    public const string Speed = "b.sim.speed";
    public const string Scenario = "b.sim.scenario";
    public const string Sample = "b.sim.sample";
    public const string Statistics = "b.sim.statistics";

    public const int MaximumStep = 100;
    public const int MaximumSample = 20;
    public const double MinimumSpeed = 0.1;
    public const double MaximumSpeed = 100;

    private const string Empty = "b.sim.empty";
    private const string State = "b.sim.state";

    private static readonly string[] CountNames = ["attempted", "suppressed", "emitted", "duplicate", "delayed", "malformed", "resets"];

    public static IReadOnlyList<OperationDescriptor> All { get; } =
    [
        Operation(Pause, "Pauses production.", "simulation.pause", Empty, State),
        Operation(Resume, "Resumes production.", "simulation.resume", Empty, State),
        Operation(Step, "Produces a number of events while paused.", "simulation.step", $"{Step}.input", State),
        Operation(Reset, "Opens a new session and restarts generation.", "simulation.reset", Empty, State),
        Operation(Speed, "Sets the logical clock multiplier.", "simulation.speed", $"{Speed}.input", State),
        Operation(Scenario, "Selects an anomaly scenario.", "simulation.scenario", $"{Scenario}.input", State),
        Operation(Sample, "Previews the first generated events without producing them.", "simulation.sample", $"{Sample}.input",
            $"{Sample}.output"),
        Operation(Statistics, "Returns cumulative production counts.", "simulation.statistics", Empty, $"{Statistics}.output"),
    ];

    public static bool IsAllowed(string operationId, int version) => All.Any(o => o.Id == operationId && o.Version == version);

    public static IEnumerable<SchemaDescriptor> Schemas()
    {
        static SchemaDescriptor Object(string id, params (string Name, JsonObject Schema)[] properties) =>
            new(id, 1, SyntheticUavB.Schemas.Object([.. properties.Select(p => p.Name)], properties));

        static JsonObject Number(double minimum, double maximum) =>
            new() { ["type"] = "number", ["minimum"] = minimum, ["maximum"] = maximum };

        static JsonObject Count() => SyntheticUavB.Schemas.Integer(0, long.MaxValue);

        yield return Object(Empty);
        yield return Object($"{Step}.input", ("count", SyntheticUavB.Schemas.Integer(1, MaximumStep)));
        yield return Object($"{Speed}.input", ("multiplier", Number(MinimumSpeed, MaximumSpeed)));
        yield return Object($"{Scenario}.input", ("scenario", SyntheticUavB.Schemas.Choice(InspectionScenarios.Names)));
        yield return Object($"{Sample}.input", ("count", SyntheticUavB.Schemas.Integer(1, MaximumSample)));
        yield return Object(State,
            ("paused", new JsonObject { ["type"] = "boolean" }),
            ("speed", Number(MinimumSpeed, MaximumSpeed)),
            ("scenario", SyntheticUavB.Schemas.Choice(InspectionScenarios.Names)),
            ("generation", SyntheticUavB.Schemas.Integer(1, long.MaxValue)));
        yield return Object($"{Sample}.output",
            ("samples", SyntheticUavB.Schemas.Array(new JsonObject { ["type"] = "object" }, MaximumSample)));
        yield return Object($"{Statistics}.output", [.. CountNames.Select(name => (name, Count()))]);
    }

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

    private static OperationDescriptor Operation(
        string id, string description, string capability, string input, string output) =>
        new(InspectionCatalog.ProviderId, id, 1, description, "simulation", [capability],
            new OperationSchemaReference(input, 1), new OperationSchemaReference(output, 1),
            new OperationTargetPolicy(OperationTargetRequirement.None, []),
            new OperationTimeout(100, 30_000, OperationTimeout.CeilingMs), SupportsProgress: false, Cancellable: false);
}
