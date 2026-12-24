using System.Diagnostics.CodeAnalysis;
using System.Text;
using System.Text.Json;
using System.Text.Unicode;
using Moav.Contracts.Errors;
using Moav.Contracts.Identity;
using Moav.Contracts.Requests;

namespace Moav.Application.Requests.Admission;

/// <summary>
/// Reads the body of a submission from its bytes, so duplicate members, exact number text and input limits are all visible.
/// </summary>
public static class SubmissionEnvelope
{
    /// <summary>Largest operation input, as UTF-8 JSON (operations.md "Resource ceilings").</summary>
    public const int MaximumInputBytes = 256 * 1024;

    /// <summary>Deepest nesting of containers in an input.</summary>
    public const int MaximumInputDepth = 32;

    /// <summary>Largest body worth reading: a maximal input and the other members.</summary>
    public const int MaximumBodyBytes = MaximumInputBytes + (16 * 1024);

    // Above the input limit, so a moderately deeper input is reported as a limit rather than as unreadable JSON.
    private static readonly JsonDocumentOptions Parsing = new() { MaxDepth = 64 };

    internal static bool TryRead(
        ReadOnlyMemory<byte> body,
        string adapterInstanceId,
        [NotNullWhen(true)] out SubmitRequest? submission,
        [NotNullWhen(true)] out string? fingerprint,
        [NotNullWhen(false)] out AdmissionRejection? rejection)
    {
        submission = null;
        fingerprint = null;
        try
        {
            submission = Read(body);
            fingerprint = CanonicalFingerprint.Compute(adapterInstanceId, submission);
            rejection = null;
            return true;
        }
        catch (EnvelopeException error)
        {
            rejection = error.Rejection;
        }
        catch (JsonException)
        {
            rejection = Malformed("The body is not well-formed JSON within the nesting limit.").Rejection;
        }
        catch (FormatException error)
        {
            rejection = Malformed(error.Message, "/input").Rejection;
        }
        catch (InvalidOperationException)
        {
            // Escaped lone surrogates surface only when the text is read.
            rejection = Malformed("The body holds text that is not valid Unicode.").Rejection;
        }

        submission = null;
        return false;
    }

    private static SubmitRequest Read(ReadOnlyMemory<byte> body)
    {
        if (body.Length > MaximumBodyBytes)
        {
            throw Limit($"The body exceeds {MaximumBodyBytes} bytes.");
        }

        if (body.Span.StartsWith(Encoding.UTF8.Preamble))
        {
            body = body[Encoding.UTF8.Preamble.Length..];
        }

        if (!Utf8.IsValid(body.Span))
        {
            throw Malformed("The body is not valid UTF-8.");
        }

        using var document = JsonDocument.Parse(body, Parsing);
        if (document.RootElement.ValueKind != JsonValueKind.Object)
        {
            throw Malformed("The body must be a JSON object.");
        }

        var members = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
        foreach (var member in document.RootElement.EnumerateObject())
        {
            if (member.Name is not ("providerId" or "operationId" or "operationVersion" or "idempotencyKey" or "input"
                or "entityId" or "correlationId" or "applicationId" or "clientId" or "timeoutMs"))
            {
                throw Malformed("The body has an unknown member.");
            }

            if (!members.TryAdd(member.Name, member.Value))
            {
                throw Malformed("The body repeats a member.", "/" + member.Name);
            }
        }

        var providerId = Required(members, "providerId");
        var operationId = Required(members, "operationId");
        var key = Required(members, "idempotencyKey");
        if (!members.TryGetValue("operationVersion", out var version) ||
            version.ValueKind != JsonValueKind.Number || !version.TryGetInt32(out var operationVersion) || operationVersion < 1)
        {
            throw Malformed("operationVersion must be a positive integer.", "/operationVersion");
        }

        if (!members.TryGetValue("input", out var input))
        {
            throw Malformed("input is required.", "/input");
        }

        if (Encoding.UTF8.GetByteCount(input.GetRawText()) > MaximumInputBytes)
        {
            throw Limit($"input exceeds {MaximumInputBytes} bytes.", "/input");
        }

        if (IsDeeperThan(input, MaximumInputDepth))
        {
            throw Limit($"input is nested deeper than {MaximumInputDepth}.", "/input");
        }

        int? timeoutMs = null;
        if (members.TryGetValue("timeoutMs", out var timeout) && timeout.ValueKind != JsonValueKind.Null)
        {
            timeoutMs = timeout.ValueKind == JsonValueKind.Number && timeout.TryGetInt32(out var value) && value > 0
                ? value
                : throw Malformed("timeoutMs must be a positive integer.", "/timeoutMs");
        }

        return new SubmitRequest(
            providerId,
            operationId,
            operationVersion,
            key,
            input,
            Optional(members, "entityId"),
            Optional(members, "correlationId"),
            Optional(members, "applicationId"),
            Optional(members, "clientId"),
            timeoutMs);
    }

    private static string Required(Dictionary<string, JsonElement> members, string name) =>
        Optional(members, name) ?? throw Malformed($"{name} is required.", "/" + name);

    private static string? Optional(Dictionary<string, JsonElement> members, string name)
    {
        if (!members.TryGetValue(name, out var member) || member.ValueKind == JsonValueKind.Null)
        {
            return null;
        }

        var text = member.ValueKind == JsonValueKind.String ? member.GetString() : null;
        if (string.IsNullOrWhiteSpace(text))
        {
            throw Malformed($"{name} must be a non-empty string.", "/" + name);
        }

        return text.Length <= ResourceId.MaxLength
            ? text
            : throw Limit($"{name} exceeds {ResourceId.MaxLength} characters.", "/" + name);
    }

    // Recursion is bounded by the parser's depth limit.
    internal static bool IsDeeperThan(JsonElement value, int remaining) => value.ValueKind switch
    {
        JsonValueKind.Object => remaining == 0 || value.EnumerateObject().Any(m => IsDeeperThan(m.Value, remaining - 1)),
        JsonValueKind.Array => remaining == 0 || value.EnumerateArray().Any(item => IsDeeperThan(item, remaining - 1)),
        _ => false,
    };

    private static EnvelopeException Malformed(string detail, string? field = null) =>
        new(new AdmissionRejection(AdmissionFailure.Malformed, ErrorCodes.ValidationFailed, detail, field));

    private static EnvelopeException Limit(string detail, string? field = null) =>
        new(new AdmissionRejection(AdmissionFailure.Malformed, ErrorCodes.LimitExceeded, detail, field));

    private sealed class EnvelopeException(AdmissionRejection rejection) : Exception(rejection.Detail)
    {
        public AdmissionRejection Rejection { get; } = rejection;
    }
}
