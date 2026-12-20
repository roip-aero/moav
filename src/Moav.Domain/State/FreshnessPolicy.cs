using Moav.Contracts.Quality;

namespace Moav.Domain.State;

/// <summary>
/// Freshness from elapsed receipt time of the last eligible measurement and the descriptor threshold
/// (contracts.md "Quality and restoration"). Elapsed time keeps counting across pauses.
/// </summary>
public static class FreshnessPolicy
{
    /// <summary>Evaluates freshness at <paramref name="now"/>.</summary>
    /// <param name="lastEligibleReceipt">Receipt time of the latest eligible observation, or null if none.</param>
    /// <param name="staleAfterMs">Descriptor threshold, or null when none is declared.</param>
    /// <param name="now">Current gateway time.</param>
    public static Freshness Evaluate(DateTimeOffset? lastEligibleReceipt, int? staleAfterMs, DateTimeOffset now)
    {
        if (lastEligibleReceipt is not { } receipt)
        {
            return Freshness.NeverReceived;
        }

        if (staleAfterMs is not { } threshold)
        {
            return Freshness.Unknown;
        }

        return now - receipt > TimeSpan.FromMilliseconds(threshold) ? Freshness.Stale : Freshness.Fresh;
    }
}
