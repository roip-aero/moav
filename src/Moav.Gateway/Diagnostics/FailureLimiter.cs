using System.Collections.Concurrent;

namespace Moav.Gateway.Diagnostics;

/// <summary>
/// Rate limit of repeated failure logs: one entry per key and interval. Keys must come from a bounded set (a fixed category
/// plus an exception type or reason code), never from identifiers or payloads.
/// </summary>
internal sealed class FailureLimiter(TimeProvider time)
{
    public static readonly TimeSpan Interval = TimeSpan.FromMinutes(1);

    private readonly ConcurrentDictionary<string, long> logged = new(StringComparer.Ordinal);

    /// <summary>True when <paramref name="key"/> may be logged now.</summary>
    public bool Allow(string key)
    {
        var now = time.GetTimestamp();
        while (true)
        {
            if (!logged.TryGetValue(key, out var last))
            {
                if (logged.TryAdd(key, now))
                {
                    return true;
                }
            }
            else if (time.GetElapsedTime(last, now) < Interval)
            {
                return false;
            }
            else if (logged.TryUpdate(key, now, last))
            {
                return true;
            }
        }
    }
}
