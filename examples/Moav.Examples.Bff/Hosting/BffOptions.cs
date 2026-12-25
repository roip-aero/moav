namespace Moav.Examples.Bff.Hosting;

/// <summary>One gateway instance this application uses.</summary>
public sealed class GatewayOptions
{
    public string Name { get; set; } = string.Empty;

    public Uri? BaseAddress { get; set; }
}

/// <summary>Configuration section <c>Bff</c>.</summary>
public sealed class BffOptions
{
    public const string Section = "Bff";

    public IList<GatewayOptions> Gateways { get; } = [];

    /// <summary>The application's own database, relative to the content root. Never a gateway's file.</summary>
    public string DatabasePath { get; set; } = "data/bff-records.db";

    public int CollectIntervalMs { get; set; } = 1000;

    /// <summary>Delay between attempts to reach a gateway or to re-establish a consumer's interest.</summary>
    public int RetryDelayMs { get; set; } = 500;

    /// <summary>
    /// How long a gateway may answer requests while the live connection to it is still reconnecting, before the connection
    /// is replaced. Above the SDK's longest reconnect delay (30 s), so a healthy reconnect is never cut short.
    /// </summary>
    public int ReconnectStallMs { get; set; } = 35_000;

    public int MaxStreamsPerConsumer { get; set; } = 100;

    public void Validate()
    {
        if (Gateways.Count == 0
            || Gateways.Any(g => string.IsNullOrWhiteSpace(g.Name) || g.BaseAddress is null)
            || Gateways.Select(g => g.Name).Distinct(StringComparer.Ordinal).Count() != Gateways.Count
            || Gateways.Select(g => g.BaseAddress!.AbsoluteUri.TrimEnd('/')).Distinct(StringComparer.OrdinalIgnoreCase).Count() != Gateways.Count)
        {
            throw new InvalidOperationException("Bff:Gateways needs entries with a unique Name and a unique BaseAddress.");
        }

        ArgumentException.ThrowIfNullOrWhiteSpace(DatabasePath);
        ArgumentOutOfRangeException.ThrowIfLessThan(CollectIntervalMs, 10);
        ArgumentOutOfRangeException.ThrowIfLessThan(RetryDelayMs, 10);
        ArgumentOutOfRangeException.ThrowIfLessThan(ReconnectStallMs, 1000);
        ArgumentOutOfRangeException.ThrowIfLessThan(MaxStreamsPerConsumer, 1);
    }
}
