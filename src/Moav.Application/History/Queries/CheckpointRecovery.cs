using System.Runtime.CompilerServices;
using Moav.Application.History.Contracts;
using Moav.Application.History.Models;

namespace Moav.Application.History.Queries;

public static class CheckpointRecovery
{
    /// <summary>
    /// Capture one committed boundary when enumeration begins. A rejected checkpoint
    /// produces a terminal page with its status. No transaction spans a yield.
    /// </summary>
    public static async IAsyncEnumerable<RecoveryPage> RecoverPagesAsync(this IHistoryRecovery history,
        StoragePosition? after, int pageSize = 10_000, [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        var through = await history.GetPositionAsync(cancellationToken).ConfigureAwait(false);
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var page = await history.RecoverAsync(new(after, through, pageSize), cancellationToken).ConfigureAwait(false);
            yield return page;
            if (page.Status != PositionStatus.Available || !page.HasMore)
            {
                yield break;
            }
            after = page.Items[^1].Position;
        }
    }
}
