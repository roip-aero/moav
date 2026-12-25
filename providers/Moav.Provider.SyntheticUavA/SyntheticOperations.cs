using System.Collections.Frozen;
using System.Text.Json;
using Moav.Contracts.Errors;
using Moav.Contracts.Requests;
using Moav.Contracts.Serialization;
using Moav.Provider.Abstractions;

namespace Moav.Provider.SyntheticUavA;

/// <summary>
/// The allowlisted synthetic operations. A catalog may describe only these; nothing is resolved from names, scripts or
/// addresses in the catalog or the input. Results depend only on the seed, target and input.
/// </summary>
internal static class SyntheticOperations
{
    private delegate Task<OperationResult> Handler(
        OperationInvocation invocation, int seed, TimeProvider time, IProgress<RequestProgress> progress, CancellationToken cancellationToken);

    private static readonly FrozenDictionary<(string Id, int Version), Handler> Handlers =
        new Dictionary<(string, int), Handler>
        {
            [("a.generate-sample", 1)] = GenerateSampleAsync,
            [("a.run-steps", 1)] = RunStepsAsync,
            [("a.fail", 1)] = (_, _, _, _, _) =>
                Task.FromResult(OperationResult.Failure(ErrorCodes.ProviderFailure, "Deliberate synthetic failure.")),
            // Violates the fixture's output schema on purpose; the gateway's validation must reject it.
            [("a.invalid-output", 1)] = (_, _, _, _, _) => Task.FromResult(Success(new { ok = "not-a-boolean" })),
            [("a.acknowledge", 1)] = (_, _, _, _, _) => Task.FromResult(Success<object?>(null)),
        }.ToFrozenDictionary();

    public static bool IsAllowed(string operationId, int version) => Handlers.ContainsKey((operationId, version));

    public static Task<OperationResult> ExecuteAsync(
        OperationInvocation invocation, int seed, TimeProvider time, IProgress<RequestProgress> progress, CancellationToken cancellationToken) =>
        Handlers[(invocation.OperationId, invocation.OperationVersion)](invocation, seed, time, progress, cancellationToken);

    private static Task<OperationResult> GenerateSampleAsync(
        OperationInvocation invocation, int seed, TimeProvider time, IProgress<RequestProgress> progress, CancellationToken cancellationToken)
    {
        if (!TryReadInt(invocation.Input, "count", 1, 20, out var count))
        {
            return Task.FromResult(InvalidInput());
        }

        var random = StableRandom.ForGenerator(seed, $"{invocation.EntityId}/{invocation.OperationId}");
        var samples = Enumerable.Range(0, count).Select(_ => random.NextInt(101)).ToArray();
        return Task.FromResult(Success(new { samples }));
    }

    private static async Task<OperationResult> RunStepsAsync(
        OperationInvocation invocation, int seed, TimeProvider time, IProgress<RequestProgress> progress, CancellationToken cancellationToken)
    {
        if (!TryReadInt(invocation.Input, "steps", 1, 20, out var steps) || !TryReadInt(invocation.Input, "stepMs", 0, 10_000, out var stepMs))
        {
            return InvalidInput();
        }

        for (var step = 1; step <= steps; step++)
        {
            await Task.Delay(TimeSpan.FromMilliseconds(stepMs), time, cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();
            progress.Report(new RequestProgress(step * 100 / steps, "step", null));
        }

        return Success(new { completedSteps = steps });
    }

    internal static bool TryReadInt(JsonElement input, string name, int minimum, int maximum, out int value)
    {
        value = 0;
        if (input.ValueKind != JsonValueKind.Object || !input.TryGetProperty(name, out var property) ||
            property.ValueKind != JsonValueKind.Number || !property.TryGetDecimal(out var number) ||
            number < minimum || number > maximum || decimal.Truncate(number) != number)
        {
            return false;
        }

        // Decimal parsing can round a long fraction. Compare the original JSON number exactly.
        value = (int)number;
        return JsonElement.DeepEquals(property, JsonSerializer.SerializeToElement(value, MoavJson.Options));
    }

    private static OperationResult Success<T>(T output) =>
        OperationResult.Success(JsonSerializer.SerializeToElement(output, MoavJson.Options));

    private static OperationResult InvalidInput() =>
        OperationResult.Failure(ErrorCodes.InputSchemaInvalid, "The input is not supported by the synthetic operation.");
}
