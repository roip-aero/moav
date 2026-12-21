using System.Buffers.Text;
using System.Globalization;
using System.Text;
using Moav.Contracts.Observations;

namespace Moav.Gateway.Api;

/// <summary>
/// Offset paging over immutable catalog collections. The cursor is opaque to clients: base64url of the catalog revision and
/// the next offset, so a cursor from another revision (a restarted deployment) is rejected rather than misapplied.
/// </summary>
internal static class PageCursor
{
    public const int DefaultLimit = 100;
    public const int MaxLimit = 500;

    public static string Encode(string revision, int offset) =>
        Base64Url.EncodeToString(Encoding.UTF8.GetBytes(string.Create(CultureInfo.InvariantCulture, $"{revision}|{offset}")));

    public static bool TryDecode(string cursor, string revision, out int offset)
    {
        offset = 0;
        string text;
        try
        {
            text = Encoding.UTF8.GetString(Base64Url.DecodeFromChars(cursor));
        }
        catch (FormatException)
        {
            return false;
        }

        var separator = text.LastIndexOf('|');
        return separator > 0
            && string.Equals(text[..separator], revision, StringComparison.Ordinal)
            && int.TryParse(text.AsSpan(separator + 1), NumberStyles.None, CultureInfo.InvariantCulture, out offset);
    }

    /// <summary>Builds a page, or returns an error detail when <paramref name="limit"/> or <paramref name="cursor"/> is invalid.</summary>
    public static (Page<T>? Page, string? Error) Build<T>(IReadOnlyList<T> items, string revision, int? limit, string? cursor)
    {
        var take = limit ?? DefaultLimit;
        if (take is < 1 or > MaxLimit)
        {
            return (null, $"limit must be between 1 and {MaxLimit}.");
        }

        var offset = 0;
        if (cursor is not null && (!TryDecode(cursor, revision, out offset) || offset > items.Count))
        {
            return (null, "cursor is invalid or belongs to another catalog revision.");
        }

        var pageItems = items.Skip(offset).Take(take).ToList();
        var next = offset + pageItems.Count;
        var hasMore = next < items.Count;
        return (new Page<T>(pageItems, hasMore ? Encode(revision, next) : null, hasMore, revision), null);
    }
}
