using System.Text.Json;
using Moav.Contracts.Errors;
using Moav.Contracts.Serialization;
using Moav.Provider.Abstractions;
using Moav.Simulation.Control;

namespace Moav.Provider.SyntheticUavA;

/// <summary>The allowlisted <c>a.sim.*</c> controls of simulation mode. None of them waits for the producer.</summary>
internal static class SimulationOperations
{
    public const string Prefix = "a.sim.";

    private static readonly string[] Names = ["pause", "resume", "step", "reset", "speed", "scenario", "sample", "statistics"];

    public static bool IsAllowed(string operationId, int version) =>
        version == 1 && operationId.StartsWith(Prefix, StringComparison.Ordinal) && Names.Contains(operationId[Prefix.Length..]);

    public static OperationResult Execute(string operationId, JsonElement input, SimulationCore core)
    {
        if (input.ValueKind != JsonValueKind.Object)
        {
            return InvalidInput();
        }

        lock (core.Gate)
        {
            var controller = core.Controller;
            switch (operationId[Prefix.Length..])
            {
                case "pause":
                    return State(controller.Pause());
                case "resume":
                    return State(controller.Resume());
                case "reset":
                    return State(controller.Reset());
                case "step":
                    return SyntheticOperations.TryReadInt(input, "count", 1, SimulationController.MaximumStep, out var steps)
                        ? State(controller.Step(steps))
                        : InvalidInput();
                case "speed":
                    return input.TryGetProperty("speed", out var speed) && speed.ValueKind == JsonValueKind.Number
                        && speed.TryGetDouble(out var multiplier)
                            ? State(controller.SetSpeed(multiplier))
                            : InvalidInput();
                case "scenario":
                    return input.TryGetProperty("scenario", out var name) && name.ValueKind == JsonValueKind.String
                        ? State(controller.SelectScenario(name.GetString()!))
                        : InvalidInput();
                case "sample":
                    return SyntheticOperations.TryReadInt(input, "count", 1, 20, out var count)
                        ? Success(new { samples = core.Sample(count) })
                        : InvalidInput();
                default:
                    var counts = controller.Statistics.Anomalies;
                    return Success(new
                    {
                        attempted = counts.Attempted,
                        suppressed = counts.Suppressed,
                        emitted = counts.Emitted,
                        duplicate = counts.Duplicate,
                        delayed = counts.Delayed,
                        malformed = counts.Malformed,
                    });
            }
        }
    }

    // The source session ID is left out, so equal inputs give equal outputs.
    private static OperationResult State(ControlResult result) => result.Status switch
    {
        ControlStatus.Applied => Success(new
        {
            generation = result.State.Generation,
            paused = result.State.Paused,
            speed = result.State.Speed,
            scenario = result.State.Scenario,
        }),
        ControlStatus.NotPaused => OperationResult.Failure(ErrorCodes.ProviderFailure, "Step requires a paused simulation."),
        ControlStatus.StepCapacityExceeded => OperationResult.Failure(ErrorCodes.LimitExceeded, "Too many steps are pending."),
        _ => InvalidInput(),
    };

    private static OperationResult Success<T>(T output) =>
        OperationResult.Success(JsonSerializer.SerializeToElement(output, MoavJson.Options));

    private static OperationResult InvalidInput() =>
        OperationResult.Failure(ErrorCodes.InputSchemaInvalid, "The input is not supported by the synthetic operation.");
}
