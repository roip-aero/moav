using System.Net;
using System.Text.Json;
using Moav.Contracts.Subscriptions;

namespace Moav.Client;

/// <summary>Base type of every exception the SDK raises for gateway, compatibility, subscription and transport failures.</summary>
public abstract class MoavException : Exception
{
    /// <summary>Creates an exception.</summary>
    protected MoavException(string message, Exception? innerException = null)
        : base(message, innerException)
    {
    }
}

/// <summary>
/// The gateway answered a REST call with an error status. Fields come from the RFC 9457 problem response when present.
/// </summary>
public sealed class MoavApiException : MoavException
{
    /// <summary>Creates an exception from a problem response.</summary>
    public MoavApiException(
        HttpStatusCode status,
        string? code,
        string? title,
        string? detail,
        string? traceId,
        JsonElement? errors,
        IReadOnlyList<StreamRejection>? rejections)
        : base(BuildMessage(status, code, title, detail))
    {
        Status = status;
        Code = code;
        Title = title;
        Detail = detail;
        TraceId = traceId;
        Errors = errors;
        Rejections = rejections ?? [];
    }

    /// <summary>HTTP status.</summary>
    public HttpStatusCode Status { get; }

    /// <summary>Stable error code (<see cref="Contracts.Errors.ErrorCodes"/>), or null when the response was not a Moav problem.</summary>
    public string? Code { get; }

    /// <summary>Problem title.</summary>
    public string? Title { get; }

    /// <summary>Problem detail.</summary>
    public string? Detail { get; }

    /// <summary>W3C trace ID of the failed request, for correlation with gateway telemetry.</summary>
    public string? TraceId { get; }

    /// <summary>Server-requested delay from a <c>Retry-After</c> header of a transient failure, if any.</summary>
    public TimeSpan? RetryAfter { get; internal init; }

    /// <summary>Raw <c>errors</c> extension (field errors or stream rejections), if any.</summary>
    public JsonElement? Errors { get; }

    /// <summary>Stream rejections when the <c>errors</c> extension lists rejected streams; otherwise empty.</summary>
    public IReadOnlyList<StreamRejection> Rejections { get; }

    private static string BuildMessage(HttpStatusCode status, string? code, string? title, string? detail)
    {
        var text = $"The gateway returned {(int)status} {status}";
        if (code is not null)
        {
            text += $" ({code})";
        }

        if (!string.IsNullOrEmpty(detail ?? title))
        {
            text += $": {detail ?? title}";
        }

        return text + ".";
    }
}

/// <summary>The gateway's API version is not compatible with this SDK. Reconnecting does not help.</summary>
public sealed class MoavCompatibilityException : MoavException
{
    /// <summary>Creates an exception.</summary>
    public MoavCompatibilityException(string? serverApiVersion, string clientApiVersion)
        : base($"The gateway API version '{serverApiVersion}' is not compatible with this client (API {clientApiVersion}).")
    {
        ServerApiVersion = serverApiVersion;
        ClientApiVersion = clientApiVersion;
    }

    /// <summary>
    /// Creates an exception for a contract incompatibility other than the API version: a schema identity or version, a
    /// signal type, or a schema keyword this client cannot validate. <see cref="ServerApiVersion"/> is null.
    /// </summary>
    public MoavCompatibilityException(string message)
        : base(message) => ClientApiVersion = Contracts.System.ApiVersions.Current;

    /// <summary>API version advertised by the gateway.</summary>
    public string? ServerApiVersion { get; }

    /// <summary>API version implemented by this SDK.</summary>
    public string ClientApiVersion { get; }
}

/// <summary>
/// A payload from the gateway failed validation: a value that does not represent its declared type, or a report that
/// violates its schema. The payload was not handed to the caller.
/// </summary>
public sealed class MoavValidationException : MoavException
{
    /// <summary>Creates an exception.</summary>
    public MoavValidationException(string message, Exception? innerException = null)
        : base(message, innerException)
    {
    }
}

/// <summary>A client-side resource ceiling was reached, for example the schema validation budget.</summary>
public sealed class MoavResourceException : MoavException
{
    /// <summary>Creates an exception.</summary>
    public MoavResourceException(string message, Exception? innerException = null)
        : base(message, innerException)
    {
    }
}

/// <summary>
/// A subscription was rejected (per-stream reasons in <see cref="Rejections"/>, or a request-level code such as
/// <c>DUPLICATE_SUBSCRIPTION</c> or <c>LIMIT_EXCEEDED</c>), or a live subscription faulted.
/// </summary>
public sealed class MoavSubscriptionException : MoavException
{
    /// <summary>Code used when a subscription faults because its buffer overflowed under <see cref="SubscriptionOverflowPolicy.Fault"/>.</summary>
    public const string BufferOverflowCode = "BUFFER_OVERFLOW";

    /// <summary>Code used when the gateway reported a <c>DeliveryGap</c> and closed the subscription (see <see cref="Gap"/>).</summary>
    public const string DeliveryGapCode = "DELIVERY_GAP";

    /// <summary>Code used when a subscription is closed before its snapshot completed.</summary>
    public const string ClosedCode = "CLOSED";

    /// <summary>
    /// The gateway violated the subscription protocol (a missing or contradictory acknowledgement, or an invalid snapshot). The
    /// subscription was released.
    /// </summary>
    public const string ProtocolErrorCode = "PROTOCOL_ERROR";

    /// <summary>Creates an exception.</summary>
    public MoavSubscriptionException(string subscriptionId, string code, string message, IReadOnlyList<StreamRejection>? rejections = null, Exception? innerException = null, DeliveryGap? gap = null)
        : base(message, innerException)
    {
        SubscriptionId = subscriptionId;
        Code = code;
        Rejections = rejections ?? [];
        Gap = gap;
    }

    /// <summary>The gap that closed the subscription when <see cref="Code"/> is <see cref="DeliveryGapCode"/>.</summary>
    public DeliveryGap? Gap { get; }

    /// <summary>The subscription concerned.</summary>
    public string SubscriptionId { get; }

    /// <summary>Stable error code (<see cref="Contracts.Errors.ErrorCodes"/> or <see cref="BufferOverflowCode"/>).</summary>
    public string Code { get; }

    /// <summary>Every rejected stream with its reason, when the gateway rejected individual streams.</summary>
    public IReadOnlyList<StreamRejection> Rejections { get; }
}

/// <summary>
/// The gateway could not be reached, the connection was lost, or a call timed out. Wraps transport exceptions.
/// </summary>
public class MoavConnectionException : MoavException
{
    /// <summary>Creates an exception.</summary>
    public MoavConnectionException(string message, Exception? innerException = null)
        : base(message, innerException)
    {
    }
}

/// <summary>
/// The gateway refused the real-time connection because it already serves its maximum number of connections
/// (<see cref="Contracts.Errors.ErrorCodes.ConnectionLimitExceeded"/>). <see cref="ICommunicationClient.ConnectAsync"/>
/// does not retry it: close an unused connection, or try again later with backoff. An automatic reconnect that meets the
/// limit keeps retrying with backoff and reports this exception to whoever is waiting for the connection.
/// </summary>
public sealed class MoavConnectionLimitException : MoavConnectionException
{
    /// <summary>Creates an exception.</summary>
    public MoavConnectionLimitException(Exception? innerException = null)
        : base("The gateway reached its connection limit. Close an unused connection or retry later with backoff.", innerException)
    {
    }

    /// <summary>Stable error code.</summary>
    public string Code { get; } = Contracts.Errors.ErrorCodes.ConnectionLimitExceeded;

    /// <summary>
    /// The limit failure that <paramref name="error"/> reports, or null. Negotiation answers 429; a connection refused after
    /// the handshake is closed with a hub error carrying the code.
    /// </summary>
    internal static MoavConnectionLimitException? From(Exception? error)
    {
        for (var cause = error; cause is not null; cause = cause.InnerException)
        {
            if (cause is MoavConnectionLimitException limit)
            {
                return limit;
            }

            if (cause is HttpRequestException { StatusCode: HttpStatusCode.TooManyRequests }
                || cause.Message.Contains(Contracts.Errors.ErrorCodes.ConnectionLimitExceeded, StringComparison.Ordinal))
            {
                return new MoavConnectionLimitException(error);
            }
        }

        return null;
    }
}
