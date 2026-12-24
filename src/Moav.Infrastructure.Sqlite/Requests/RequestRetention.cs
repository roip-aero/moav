using Moav.Application.Requests.Abstractions;

namespace Moav.Infrastructure.Sqlite.Requests;

/// <summary>
/// Applies the request retention period, independent of observation retention. The host decides when to call it.
/// </summary>
public sealed class RequestRetention
{
    /// <summary>The default period, which is also the shortest one allowed: keys live at least this long.</summary>
    public static readonly TimeSpan DefaultPeriod = TimeSpan.FromHours(24);

    private readonly IRequestRetention ledger;
    private readonly TimeProvider time;
    private readonly TimeSpan period;

    /// <summary>Creates the policy.</summary>
    public RequestRetention(IRequestRetention ledger, TimeProvider time, TimeSpan? period = null)
    {
        ArgumentNullException.ThrowIfNull(ledger);
        ArgumentNullException.ThrowIfNull(time);
        this.period = period ?? DefaultPeriod;
        ArgumentOutOfRangeException.ThrowIfLessThan(this.period, DefaultPeriod, nameof(period));
        this.ledger = ledger;
        this.time = time;
    }

    /// <summary>Removes up to <paramref name="maximum"/> expired terminal requests and returns how many.</summary>
    public Task<int> PurgeExpiredAsync(int maximum, CancellationToken cancellationToken) =>
        ledger.PurgeAsync(time.GetUtcNow() - period, maximum, cancellationToken);
}
