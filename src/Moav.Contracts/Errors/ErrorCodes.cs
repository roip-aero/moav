namespace Moav.Contracts.Errors;

/// <summary>Stable error codes carried in ProblemDetails <c>code</c> and in stream rejections.</summary>
public static class ErrorCodes
{
    /// <summary>Request body or parameters failed validation.</summary>
    public const string ValidationFailed = "VALIDATION_FAILED";

    /// <summary>The requested resource does not exist.</summary>
    public const string NotFound = "NOT_FOUND";

    /// <summary>A stream key names an unknown provider, entity or signal.</summary>
    public const string UnknownStream = "UNKNOWN_STREAM";

    /// <summary>A local entity ID was supplied without its providerId, or matches more than one source.</summary>
    public const string AmbiguousTarget = "AMBIGUOUS_TARGET";

    /// <summary>An identifier is malformed.</summary>
    public const string InvalidIdentifier = "INVALID_IDENTIFIER";

    /// <summary>A resource ceiling would be exceeded.</summary>
    public const string LimitExceeded = "LIMIT_EXCEEDED";

    /// <summary>The client and gateway API majors differ, or a required capability is unknown.</summary>
    public const string IncompatibleVersion = "INCOMPATIBLE_VERSION";

    /// <summary>A subscription ID is already in use on this connection.</summary>
    public const string DuplicateSubscription = "DUPLICATE_SUBSCRIPTION";

    /// <summary>No provider is configured or the provider is unavailable.</summary>
    public const string ProviderUnavailable = "PROVIDER_UNAVAILABLE";

    /// <summary>Unexpected server error. Details are never exposed.</summary>
    public const string InternalError = "INTERNAL_ERROR";
}

/// <summary>ProblemDetails extension member names used by the gateway.</summary>
public static class ProblemExtensions
{
    /// <summary>Stable error code.</summary>
    public const string Code = "code";

    /// <summary>W3C trace ID of the failed request.</summary>
    public const string TraceId = "traceId";

    /// <summary>Caller-supplied correlation ID, when applicable.</summary>
    public const string CorrelationId = "correlationId";

    /// <summary>Field errors keyed by JSON Pointer or parameter name.</summary>
    public const string Errors = "errors";
}
