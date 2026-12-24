using System.Buffers;
using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;
using Moav.Contracts.Requests;

namespace Moav.Application.Requests.Admission;

/// <summary>
/// The canonical fingerprint of a submission (contracts/fixtures/requests/README.md): a hash of the execution-relevant
/// content with object members sorted and numbers reduced to their exact decimal value, never through binary floating point.
/// </summary>
internal static class CanonicalFingerprint
{
    private const int MaximumExponentDigits = 15;

    /// <summary>Computes the fingerprint.</summary>
    /// <exception cref="FormatException">The input repeats a member name or has a number with an unsupported exponent.</exception>
    /// <exception cref="InvalidOperationException">The input holds text that is not valid Unicode.</exception>
    public static string Compute(string adapterInstanceId, SubmitRequest submission)
    {
        var buffer = new ArrayBufferWriter<byte>();
        using (var writer = new Utf8JsonWriter(buffer))
        {
            writer.WriteStartObject();
            writer.WriteString("adapterInstanceId", adapterInstanceId);
            writer.WriteString("providerId", submission.ProviderId);
            writer.WriteString("operationId", submission.OperationId);
            writer.WriteNumber("operationVersion", submission.OperationVersion);
            if (submission.EntityId is not null)
            {
                writer.WriteString("entityId", submission.EntityId);
            }

            if (submission.TimeoutMs is { } timeout)
            {
                writer.WriteNumber("timeoutMs", timeout);
            }

            writer.WritePropertyName("input");
            Write(writer, submission.Input);
            writer.WriteEndObject();
        }

        return Convert.ToHexString(SHA256.HashData(buffer.WrittenSpan));
    }

    private static void Write(Utf8JsonWriter writer, JsonElement value)
    {
        switch (value.ValueKind)
        {
            case JsonValueKind.Object:
                writer.WriteStartObject();
                string? previous = null;
                foreach (var member in value.EnumerateObject().Select(m => (m.Name, m.Value)).OrderBy(m => m.Name, StringComparer.Ordinal))
                {
                    if (string.Equals(member.Name, previous, StringComparison.Ordinal))
                    {
                        throw new FormatException("The input repeats a member name.");
                    }

                    previous = member.Name;
                    writer.WritePropertyName(member.Name);
                    Write(writer, member.Value);
                }

                writer.WriteEndObject();
                break;
            case JsonValueKind.Array:
                writer.WriteStartArray();
                foreach (var item in value.EnumerateArray())
                {
                    Write(writer, item);
                }

                writer.WriteEndArray();
                break;
            case JsonValueKind.String:
                writer.WriteStringValue(value.GetString());
                break;
            case JsonValueKind.Number:
                writer.WriteRawValue(Number(value.GetRawText()));
                break;
            default:
                value.WriteTo(writer);
                break;
        }
    }

    /// <summary>
    /// Rewrites a valid JSON number as <c>[-]digits"e"exponent</c> without leading or trailing zero digits, so equal values
    /// have equal text.
    /// </summary>
    private static string Number(string text)
    {
        var negative = text[0] == '-';
        var mantissa = text.AsSpan(negative ? 1 : 0);
        long exponent = 0;
        var marker = mantissa.IndexOfAny('e', 'E');
        if (marker >= 0)
        {
            var power = mantissa[(marker + 1)..];
            var below = power[0] == '-';
            var magnitude = power.TrimStart("+-").TrimStart('0');
            if (magnitude.Length > MaximumExponentDigits)
            {
                throw new FormatException("A number has an unsupported exponent.");
            }

            exponent = magnitude.IsEmpty ? 0 : long.Parse(magnitude, NumberStyles.None, CultureInfo.InvariantCulture);
            exponent = below ? -exponent : exponent;
            mantissa = mantissa[..marker];
        }

        var digits = mantissa.ToString();
        var point = digits.IndexOf('.', StringComparison.Ordinal);
        if (point >= 0)
        {
            exponent -= digits.Length - point - 1;
            digits = digits.Remove(point, 1);
        }

        digits = digits.TrimStart('0');
        var significant = digits.TrimEnd('0');
        if (significant.Length == 0)
        {
            return "0";
        }

        exponent += digits.Length - significant.Length;
        return string.Create(CultureInfo.InvariantCulture, $"{(negative ? "-" : string.Empty)}{significant}e{exponent}");
    }
}
