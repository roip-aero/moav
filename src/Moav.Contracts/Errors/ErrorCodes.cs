namespace Moav.Contracts.Errors;

/// <summary>Stable error codes carried in ProblemDetails <c>code</c> and in stream rejections.</summary>
public static class ErrorCodes
{
    /// <summary>Request body or parameters failed validation.</summary>
    public const string ValidationFailed = "VALIDATION_FAILED";

    /// <summary>The requested resource does not exist.</summary>
    public const string NotFound = "NOT_FOUND";

    /// <summary>The requested catalog revision is not the active one, so its resources are not served.</summary>
    public const string CatalogRevisionUnavailable = "CATALOG_REVISION_UNAVAILABLE";

    /// <summary>A stream key names an unknown provider, entity or signal.</summary>
    public const string UnknownStream = "UNKNOWN_STREAM";

    /// <summary>A local entity ID was supplied without its providerId, or matches more than one source.</summary>
    public const string AmbiguousTarget = "AMBIGUOUS_TARGET";

    /// <summary>An identifier is malformed.</summary>
    public const string InvalidIdentifier = "INVALID_IDENTIFIER";

    /// <summary>A resource ceiling would be exceeded.</summary>
    public const string LimitExceeded = "LIMIT_EXCEEDED";

    /// <summary>
    /// The gateway already serves its maximum number of hub connections. Hub negotiation answers 429 with this code; a
    /// connection that loses the race for the last slot is closed with a hub error starting with this code. Retry with
    /// backoff or close an unused connection.
    /// </summary>
    public const string ConnectionLimitExceeded = "CONNECTION_LIMIT_EXCEEDED";

    /// <summary>The client and gateway API majors differ, or a required capability is unknown.</summary>
    public const string IncompatibleVersion = "INCOMPATIBLE_VERSION";

    /// <summary>A subscription ID is already in use on this connection.</summary>
    public const string DuplicateSubscription = "DUPLICATE_SUBSCRIPTION";

    /// <summary>No provider is configured or the provider is unavailable.</summary>
    public const string ProviderUnavailable = "PROVIDER_UNAVAILABLE";

    /// <summary>The operation is not in the catalog.</summary>
    public const string UnknownOperation = "UNKNOWN_OPERATION";

    /// <summary>The submitted operation version is not the registered one.</summary>
    public const string OperationVersionConflict = "OPERATION_VERSION_CONFLICT";

    /// <summary>The idempotency key already identifies a submission with different content.</summary>
    public const string IdempotencyKeyConflict = "IDEMPOTENCY_KEY_CONFLICT";

    /// <summary>The operation input does not conform to its schema.</summary>
    public const string InputSchemaInvalid = "INPUT_SCHEMA_INVALID";

    /// <summary>The target violates the operation's target policy or entity types.</summary>
    public const string TargetInvalid = "TARGET_INVALID";

    /// <summary>The request ledger cannot accept or read work.</summary>
    public const string LedgerUnavailable = "LEDGER_UNAVAILABLE";

    /// <summary>The running request does not support cancellation.</summary>
    public const string RequestNotCancellable = "REQUEST_NOT_CANCELLABLE";

    /// <summary>Request outcome: the provider reported or threw a failure.</summary>
    public const string ProviderFailure = "PROVIDER_FAILURE";

    /// <summary>Request outcome: the successful output does not conform to its schema; the effect is uncertain.</summary>
    public const string ProviderOutputInvalid = "PROVIDER_OUTPUT_INVALID";

    /// <summary>Request outcome: the total deadline passed. Makes no claim that work stopped.</summary>
    public const string DeadlineExceeded = "DEADLINE_EXCEEDED";

    /// <summary>Request outcome: accepted work no longer matches the registered operation.</summary>
    public const string IncompatibleOperation = "INCOMPATIBLE_OPERATION";

    /// <summary>Request outcome: execution may have happened and its outcome cannot be established.</summary>
    public const string OutcomeUnknown = "OUTCOME_UNKNOWN";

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
