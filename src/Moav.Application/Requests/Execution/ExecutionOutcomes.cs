using System.Text;
using System.Text.Json;
using Moav.Application.Catalog;
using Moav.Application.Requests.Abstractions;
using Moav.Application.Requests.Admission;
using Moav.Contracts.Errors;
using Moav.Contracts.Requests;
using Moav.Provider.Abstractions;

namespace Moav.Application.Requests.Execution;

/// <summary>How a handler ended. <see cref="HandlerEnd.Stopped"/> means it acknowledged cancellation or was never called.</summary>
internal sealed record HandlerOutcome(HandlerEnd End, JsonElement? Result = null, RequestError? Error = null, bool EffectUncertain = false);

internal enum HandlerEnd
{
    Succeeded,
    Failed,
    Stopped,
}

/// <summary>Turns handler results into bounded outcomes and states into transitions.</summary>
internal static class ExecutionOutcomes
{
    private const int CodeLength = 128;
    private const int MessageLength = 1024;
    private const int StageLength = 64;
    private const int ProgressMessageLength = 256;

    public static HandlerOutcome Threw() => Failure(ErrorCodes.ProviderFailure, "The provider failed while executing the operation.", uncertain: true);

    public static HandlerOutcome Evaluate(OperationResult? result, OperationPlan plan, int maximumOutputBytes)
    {
        if (result is null)
        {
            return Threw();
        }

        if (result.Error is { } error)
        {
            var code = string.IsNullOrEmpty(error.Code) ? ErrorCodes.ProviderFailure : error.Code;
            return Failure(Truncate(code, CodeLength), Truncate(error.Message ?? string.Empty, MessageLength), uncertain: false);
        }

        var output = result.Output!.Value;
        string? problem;
        try
        {
            problem = Encoding.UTF8.GetByteCount(output.GetRawText()) > maximumOutputBytes
                ? "The output exceeds the size limit."
                : SubmissionEnvelope.IsDeeperThan(output, SubmissionEnvelope.MaximumInputDepth)
                ? "The output exceeds the nesting limit."
                : plan.ValidateOutput(output) is null ? null : "The output does not conform to its schema.";
        }
        catch (Exception)
        {
            // Output that cannot be validated is not a result.
            problem = "The output could not be validated.";
        }

        return problem is null
            ? new HandlerOutcome(HandlerEnd.Succeeded, output)
            : Failure(ErrorCodes.ProviderOutputInvalid, problem, uncertain: true);
    }

    public static RequestProgress Bound(RequestProgress progress) => new(
        progress.Percent is { } percent ? Math.Clamp(percent, 0, 100) : null,
        progress.Stage is { } stage ? Truncate(stage, StageLength) : null,
        progress.Message is { } message ? Truncate(message, ProgressMessageLength) : null);

    public static RequestTransition Succeeded(StoredRequest request, DateTimeOffset at, JsonElement result) =>
        new(request.Detail.RequestId, request.Detail.Revision, RequestStatus.Succeeded, at, result);

    public static RequestTransition Move(StoredRequest request, RequestStatus status, DateTimeOffset at) =>
        new(request.Detail.RequestId, request.Detail.Revision, status, at);

    public static RequestTransition Fail(StoredRequest request, DateTimeOffset at, RequestError error, bool uncertain) =>
        Move(request, RequestStatus.Failed, at) with { Error = error, EffectUncertain = uncertain };

    /// <summary>Queued work that expires never ran, so its effect is certain.</summary>
    public static RequestTransition TimedOut(StoredRequest request, DateTimeOffset at) => Move(request, RequestStatus.TimedOut, at) with
    {
        Error = new RequestError(ErrorCodes.DeadlineExceeded, "The total deadline passed."),
        EffectUncertain = request.Detail.Status != RequestStatus.Accepted,
    };

    public static RequestTransition Indeterminate(StoredRequest request, DateTimeOffset at) => Move(request, RequestStatus.Indeterminate, at) with
    {
        Error = new RequestError(ErrorCodes.OutcomeUnknown, "Execution may have happened and its outcome cannot be established."),
        EffectUncertain = true,
    };

    public static RequestTransition Incompatible(StoredRequest request, DateTimeOffset at) => Fail(
        request, at, new RequestError(ErrorCodes.IncompatibleOperation, "The accepted work no longer matches a registered operation."), uncertain: false);

    private static HandlerOutcome Failure(string code, string message, bool uncertain) =>
        new(HandlerEnd.Failed, Error: new RequestError(code, message), EffectUncertain: uncertain);

    private static string Truncate(string value, int length)
    {
        if (value.Length <= length)
        {
            return value;
        }

        // Never split a surrogate pair.
        return value[..(char.IsHighSurrogate(value[length - 1]) ? length - 1 : length)];
    }
}
