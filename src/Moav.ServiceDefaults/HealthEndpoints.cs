namespace Moav.ServiceDefaults;

/// <summary>Unversioned host probe routes and the health-check tags that select them.</summary>
public static class HealthEndpoints
{
    /// <summary>Liveness probe: the essential process only.</summary>
    public const string LivePath = "/health/live";

    /// <summary>Readiness probe: every registered health check.</summary>
    public const string ReadyPath = "/health/ready";

    /// <summary>Tag for checks that belong to the liveness probe.</summary>
    public const string LiveTag = "live";

    /// <summary>Tag for checks that only gate readiness.</summary>
    public const string ReadyTag = "ready";

    internal static bool IsProbePath(string? path) =>
        path is not null
        && (path.StartsWith(LivePath, StringComparison.OrdinalIgnoreCase)
            || path.StartsWith(ReadyPath, StringComparison.OrdinalIgnoreCase));
}
