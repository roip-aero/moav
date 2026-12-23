using Moav.Application.History.Contracts;
using Moav.Application.History.Models;

namespace Moav.Infrastructure.Sqlite;

public sealed partial class SqliteHistoryStore
{
    // Recovery checkpoints conservatively expire through the greatest removed position.
    // Receipt-clock rollback can leave retained rows below that frontier. Startup walks
    // actual retained rows and may resume from one of them without promising gapless recovery.
    async Task<RecoveryPage> IHistoryRestoration.ReadRestorationAsync(RecoveryRequest request, CancellationToken cancellationToken)
    {
        var page = await RecoverAsync(request, cancellationToken).ConfigureAwait(false);
        if (page.Status != PositionStatus.Expired || request.After is null)
        {
            return page;
        }
        return await ReadAsync(tx =>
        {
            if (Resolve(tx, request.Through, out var end) != PositionStatus.Available ||
                Resolve(tx, request.After, out var start) != PositionStatus.Expired || start > end)
            {
                return page;
            }
            using var retained = Query(tx, "SELECT 1 FROM reports WHERE position=$p", ("$p", start));
            return retained.ExecuteScalar() is null ? page : Load(tx, request.Through, start, end, request.Limit, cancellationToken);
        }, cancellationToken).ConfigureAwait(false);
    }
}
