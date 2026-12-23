using System.Collections.Immutable;
using System.Text;
using System.Text.Json;

namespace Moav.Domain.Extraction;

/// <summary>Outcome of resolving a JSON Pointer against a document.</summary>
public enum PointerResolution
{
    /// <summary>The target exists and is not JSON null.</summary>
    Present,

    /// <summary>The target exists and is an explicit JSON null.</summary>
    Null,

    /// <summary>The target, or one of its parents, is missing.</summary>
    Absent,
}

/// <summary>
/// A parsed RFC 6901 JSON Pointer, prepared once at catalog load and evaluated for every report.
/// Array indices must be explicit, canonical, non-negative integers (fixed indices only; no "-").
/// </summary>
public sealed class JsonPointer
{
    private JsonPointer(string text, ImmutableArray<string> tokens)
    {
        Text = text;
        Tokens = tokens;
    }

    /// <summary>The original pointer text.</summary>
    public string Text { get; }

    /// <summary>Unescaped reference tokens.</summary>
    public ImmutableArray<string> Tokens { get; }

    /// <summary>Parses <paramref name="text"/>. Returns false for malformed pointers or invalid escapes, or wildcard tokens.</summary>
    public static bool TryParse(string? text, out JsonPointer? result)
    {
        result = null;
        if (text is null || (text.Length > 0 && text[0] != '/'))
        {
            return false;
        }

        var tokens = ImmutableArray.CreateBuilder<string>();
        if (text.Length > 0)
        {
            foreach (var raw in text[1..].Split('/'))
            {
                if (raw == "*" || !TryUnescape(raw, out var token))
                {
                    return false;
                }

                tokens.Add(token);
            }
        }

        result = new JsonPointer(text, tokens.ToImmutable());
        return true;
    }

    /// <summary>Parses <paramref name="text"/> or throws <see cref="FormatException"/>.</summary>
    public static JsonPointer Parse(string text) =>
        TryParse(text, out var parsed) ? parsed! : throw new FormatException($"'{text}' is not a valid JSON Pointer.");

    /// <summary>Resolves the pointer. <paramref name="value"/> is set only when the result is <see cref="PointerResolution.Present"/> or <see cref="PointerResolution.Null"/>.</summary>
    public PointerResolution Resolve(JsonElement document, out JsonElement value)
    {
        value = default;
        var current = document;
        foreach (var token in Tokens)
        {
            switch (current.ValueKind)
            {
                case JsonValueKind.Object when current.TryGetProperty(token, out var child):
                    current = child;
                    break;
                case JsonValueKind.Array when TryParseIndex(token, out var index) && index < current.GetArrayLength():
                    current = current[index];
                    break;
                default:
                    return PointerResolution.Absent;
            }
        }

        value = current;
        return current.ValueKind == JsonValueKind.Null ? PointerResolution.Null : PointerResolution.Present;
    }

    /// <inheritdoc />
    public override string ToString() => Text;

    private static bool TryParseIndex(string token, out int index)
    {
        index = -1;
        if (token.Length == 0 || token.Length > 9 || (token.Length > 1 && token[0] == '0'))
        {
            return false;
        }

        foreach (var c in token)
        {
            if (c is < '0' or > '9')
            {
                return false;
            }
        }

        index = int.Parse(token, global::System.Globalization.CultureInfo.InvariantCulture);
        return true;
    }

    private static bool TryUnescape(string raw, out string token)
    {
        token = raw;
        if (!raw.Contains('~', StringComparison.Ordinal))
        {
            return true;
        }

        var builder = new StringBuilder(raw.Length);
        for (var i = 0; i < raw.Length; i++)
        {
            if (raw[i] != '~')
            {
                builder.Append(raw[i]);
                continue;
            }

            if (i + 1 >= raw.Length)
            {
                return false;
            }

            switch (raw[++i])
            {
                case '0':
                    builder.Append('~');
                    break;
                case '1':
                    builder.Append('/');
                    break;
                default:
                    return false;
            }
        }

        token = builder.ToString();
        return true;
    }
}
