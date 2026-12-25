using System.Buffers;
using System.Net;
using Microsoft.Extensions.Options;
using Moav.Gateway.Api;

namespace Moav.Gateway.Composition;

/// <summary>A browser origin: <c>scheme://host[:port]</c>, normalized for comparison.</summary>
internal readonly record struct BrowserOrigin(string Scheme, string Host, int Port)
{
    // A path, query, fragment, user info or wildcard.
    private static readonly SearchValues<char> NotInAnAuthority = SearchValues.Create("/\\?#@*");

    public bool IsLoopback => Host == "localhost" || (IPAddress.TryParse(Host, out var address) && IPAddress.IsLoopback(address));

    /// <summary>Parses an http or https origin. Anything else, including <c>null</c>, a path or a wildcard, is refused.</summary>
    public static bool TryParse(string? value, out BrowserOrigin origin)
    {
        origin = default;
        var separator = value?.IndexOf("://", StringComparison.Ordinal) ?? -1;
        if (separator < 0 ||
            value!.AsSpan(separator + 3).ContainsAny(NotInAnAuthority) ||
            value!.Any(char.IsWhiteSpace) ||
            !Uri.TryCreate(value, UriKind.Absolute, out var uri) ||
            (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps) ||
            uri.Host.Length == 0)
        {
            return false;
        }

        // IdnHost is lower case for names and has no brackets for IPv6.
        origin = new(uri.Scheme, uri.IdnHost.ToLowerInvariant(), uri.Port);
        return true;
    }
}

/// <summary>
/// Answers 403 to a browser request for the REST API or a hub from an origin that is neither loopback nor configured
/// (operations.md "Development modes"). This covers negotiation, every hub transport and the WebSocket upgrade. Requests
/// without an <c>Origin</c> header pass: the filter limits which web pages may call the gateway and authenticates nobody.
/// </summary>
internal sealed class OriginFilter(IOptions<GatewayOptions> options) : IStartupFilter
{
    public const string Code = "ORIGIN_NOT_ALLOWED";

    private const string Hubs = "/hubs";

    public Action<IApplicationBuilder> Configure(Action<IApplicationBuilder> next) => app =>
    {
        var allowed = options.Value.AllowedOrigins
            .Select(value => BrowserOrigin.TryParse(value, out var origin)
                ? origin
                : throw new InvalidOperationException($"{GatewayOptions.SectionName}:{nameof(GatewayOptions.AllowedOrigins)} is invalid."))
            .ToHashSet();

        app.Use(async (context, following) =>
        {
            var path = context.Request.Path;
            if ((path.StartsWithSegments(GatewayApi.Prefix, StringComparison.OrdinalIgnoreCase) ||
                    path.StartsWithSegments(Hubs, StringComparison.OrdinalIgnoreCase)) &&
                !IsAccepted(context.Request.Headers.Origin, allowed))
            {
                await ApiProblems.Create(context, StatusCodes.Status403Forbidden, Code, "The origin is not allowed.",
                    $"Add the origin to {GatewayOptions.SectionName}:{nameof(GatewayOptions.AllowedOrigins)} to accept it.")
                    .ExecuteAsync(context).ConfigureAwait(false);
                return;
            }

            await following(context).ConfigureAwait(false);
        });
        next(app);
    };

    private static bool IsAccepted(Microsoft.Extensions.Primitives.StringValues header, HashSet<BrowserOrigin> allowed) =>
        header.Count == 0 ||
        (header.Count == 1 && BrowserOrigin.TryParse(header[0], out var origin) && (origin.IsLoopback || allowed.Contains(origin)));
}
