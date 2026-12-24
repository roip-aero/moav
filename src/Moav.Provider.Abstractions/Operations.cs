using System.Text.Json;
using Moav.Contracts.Requests;

namespace Moav.Provider.Abstractions;

/// <summary>
/// Optional port of a provider whose catalog declares operations. Read-only providers do not implement it. The gateway has
/// already committed the request as running, validated the input and target and bounded concurrency before calling it.
/// </summary>
public interface IOperationExecutor
{
    /// <summary>
    /// Executes one allowlisted operation exactly as registered; an implementation never dispatches on caller-supplied
    /// scripts, destinations or messages. Cancellation is cooperative: a cancellable execution throws
    /// <see cref="OperationCanceledException"/> to confirm it stopped. The gateway validates successful output.
    /// </summary>
    /// <param name="invocation">The work to execute.</param>
    /// <param name="progress">Receives progress. Reports never block and may be throttled by the gateway.</param>
    /// <param name="cancellationToken">Signalled on cancellation, deadline or shutdown.</param>
    Task<OperationResult> ExecuteAsync(OperationInvocation invocation, IProgress<RequestProgress> progress, CancellationToken cancellationToken);
}

/// <summary>One execution of a registered operation.</summary>
public sealed record OperationInvocation(
    string RequestId,
    string ProviderId,
    string OperationId,
    int OperationVersion,
    string? EntityId,
    JsonElement Input)
{
    /// <summary>Owned, immutable input.</summary>
    public JsonElement Input { get; init => field = value.Clone(); } = Input.Clone();
}

/// <summary>What a provider reports when an execution ends: exactly one of output or error.</summary>
public sealed record OperationResult
{
    private OperationResult(JsonElement? output, RequestError? error)
    {
        Output = output;
        Error = error;
    }

    /// <summary>Successful output, possibly an explicit JSON null. Null (C#) when the execution failed.</summary>
    public JsonElement? Output { get; }

    /// <summary>Failure, or null on success.</summary>
    public RequestError? Error { get; }

    /// <summary>A success with <paramref name="output"/>.</summary>
    public static OperationResult Success(JsonElement output) =>
        output.ValueKind == JsonValueKind.Undefined
            ? throw new ArgumentException("Output must be a JSON value.", nameof(output))
            : new(output.Clone(), null);

    /// <summary>A failure.</summary>
    public static OperationResult Failure(string code, string message)
    {
        ArgumentException.ThrowIfNullOrEmpty(code);
        ArgumentNullException.ThrowIfNull(message);
        return new(null, new RequestError(code, message));
    }
}
