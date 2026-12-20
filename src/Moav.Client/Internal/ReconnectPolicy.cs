using Microsoft.AspNetCore.SignalR.Client;

namespace Moav.Client.Internal;

/// <summary>
/// Automatic reconnect schedule (sdk.md): immediately, then after 1, 2, 5, 10 and 30 seconds, then every 30 seconds until the
/// connection is stopped. Non-zero delays get up to ±10% jitter so many clients do not reconnect in lockstep; never above 30 s.
/// </summary>
internal sealed class ReconnectPolicy : IRetryPolicy
{
    /// <summary>Nominal delays before each reconnect attempt.</summary>
    public static readonly IReadOnlyList<TimeSpan> Delays =
    [
        TimeSpan.Zero,
        TimeSpan.FromSeconds(1),
        TimeSpan.FromSeconds(2),
        TimeSpan.FromSeconds(5),
        TimeSpan.FromSeconds(10),
        TimeSpan.FromSeconds(30),
    ];

    private static readonly TimeSpan Cap = TimeSpan.FromSeconds(30);

    /// <inheritdoc />
    public TimeSpan? NextRetryDelay(RetryContext retryContext)
    {
        ArgumentNullException.ThrowIfNull(retryContext);
        var index = (int)Math.Min(retryContext.PreviousRetryCount, Delays.Count - 1);
        var nominal = Delays[index];
        if (nominal == TimeSpan.Zero)
        {
            return nominal;
        }

        var jittered = nominal * (0.9 + (Random.Shared.NextDouble() * 0.2));
        return jittered > Cap ? Cap : jittered;
    }
}
