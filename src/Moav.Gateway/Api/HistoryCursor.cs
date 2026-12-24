using System.Buffers.Text;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.AspNetCore.DataProtection;
using Moav.Application.History.Models;
using Moav.Contracts.History;

namespace Moav.Gateway.Api;

// Short-lived query cursors share a process key. Durable recovery uses storage positions.
internal sealed record HistoryCursor(string Selection, StoragePosition Boundary, long Generation,
    HistoryKey After, DateTimeOffset Expires, HistoryAvailability Metadata)
{
    private static readonly IDataProtector Protector =
        new EphemeralDataProtectionProvider().CreateProtector("Moav.History.Raw.v1");

    public static string Fingerprint<TKey>(RawQuery<TKey> query) where TKey : notnull
    {
        var selection = new
        {
            Kind = typeof(TKey).Name,
            Streams = query.Streams.Select(k => JsonSerializer.Serialize(k)).Order(StringComparer.Ordinal),
            query.From.UtcTicks,
            To = query.To.UtcTicks,
            query.TimeBasis,
            query.Mode,
            query.QualityPolicy,
            query.Required,
            query.Excluded,
            query.IncludePrevious,
            query.Limit
        };
        return Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(selection)));
    }

    public string Encode() => Base64Url.EncodeToString(Protector.Protect(JsonSerializer.SerializeToUtf8Bytes(this)));

    public static HistoryCursor? Decode(string text)
    {
        if (text.Length is 0 or > 2 * 1024 * 1024)
        {
            return null;
        }
        try
        {
            var bytes = Base64Url.DecodeFromChars(text);
            return Base64Url.EncodeToString(bytes) == text
                ? JsonSerializer.Deserialize<HistoryCursor>(Protector.Unprotect(bytes)) : null;
        }
        catch (Exception ex) when (ex is FormatException or CryptographicException or JsonException)
        {
            return null;
        }
    }
}
