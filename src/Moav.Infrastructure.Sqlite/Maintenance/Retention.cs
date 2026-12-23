using Microsoft.Data.Sqlite;
using Moav.Application.History.Contracts;
using Moav.Application.History.Models;

namespace Moav.Infrastructure.Sqlite;

public sealed partial class SqliteHistoryStore
{
    internal Action? OnRetaining { get; init; }

    async Task<RetentionResult> IHistoryMaintenance.ApplyRetentionAsync(RetentionRequest request, CancellationToken cancellationToken)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(request.Limit, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(request.Limit, 10_000);
        var result = await WriteAsync(tx => Trim(tx, request, cancellationToken), cancellationToken).ConfigureAwait(false);
        // Measure physical files after commit so this batch's WAL frames are accounted for.
        var wal = new FileInfo(path + "-wal");
        return result with { Accounting = new(new FileInfo(path).Length, wal.Exists ? wal.Length : 0, result.Accounting.ReusableBytes) };
    }

    private RetentionResult Trim(SqliteTransaction tx, RetentionRequest request, CancellationToken token)
    {
        using var select = Query(tx, """
            CREATE TEMP TABLE victims AS SELECT position,received,provider,revision FROM reports
            WHERE received<$before ORDER BY received,position LIMIT $limit
            """, ("$before", request.ReceivedBefore.UtcTicks), ("$limit", request.Limit));
        select.ExecuteNonQuery();
        token.ThrowIfCancellationRequested();
        using var latest = Prepare(tx, "SELECT revision FROM reports ORDER BY position DESC LIMIT 1");
        var activeRevision = latest.ExecuteScalar();
        using var remove = Prepare(tx, "DELETE FROM reports WHERE position IN (SELECT position FROM victims)");
        int removed = remove.ExecuteNonQuery();
        var available = Available(tx);
        bool more = available?.From < request.ReceivedBefore;
        if (removed > 0)
        {
            // A batch can split a receipt-time tie. The time frontier must stay at
            // that tick even though the deleted occurrences are already lost.
            var cutoff = more ? available!.From : request.ReceivedBefore;
            using var loss = Query(tx, """
                INSERT INTO gaps SELECT min(received),max(max(received)+1,$cut),$reason,0,count(*),provider
                FROM victims GROUP BY provider
                """, ("$cut", cutoff.UtcTicks), ("$reason", request.UnderPressure ? "diskPressure" : "retention"));
            loss.ExecuteNonQuery();
            using var update = Query(tx, """
                UPDATE storage SET expired_through=max(expired_through,(SELECT max(position) FROM victims)),
                    high=high+(high=(SELECT max(position) FROM victims)),retention_cutoff=$cut
                """, ("$cut", cutoff.UtcTicks));
            update.ExecuteNonQuery();
            // Preserve the last writer's catalog for the next append even after
            // complete expiry. Never collect staged definitions before first use.
            using var collect = Query(tx, """
                DELETE FROM catalogs WHERE revision IN (SELECT revision FROM victims)
                AND revision <> $active
                AND NOT EXISTS (SELECT 1 FROM reports WHERE reports.revision=catalogs.revision)
                """, ("$active", activeRevision));
            collect.ExecuteNonQuery();
            OnRetaining?.Invoke();
        }
        token.ThrowIfCancellationRequested();
        using var free = Prepare(tx, "SELECT page_size*freelist_count FROM pragma_page_size,pragma_freelist_count");
        return new(removed, more, available, new(0, 0, (long)free.ExecuteScalar()!));
    }
}
