using Microsoft.Data.Sqlite;
using Moav.Application.History.Models;

namespace Moav.Infrastructure.Sqlite;

public sealed partial class SqliteHistoryStore
{
    internal Action? OnRetaining { get; init; }

    public Task<long> GetRetentionGenerationAsync(CancellationToken cancellationToken) =>
        ReadAsync(tx =>
        {
            using var generation = Prepare(tx, "SELECT retention_generation FROM storage");
            return (long)generation.ExecuteScalar()!;
        }, cancellationToken);

    public async Task<RetentionResult> ApplyRetentionAsync(RetentionRequest request, CancellationToken cancellationToken)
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
                UPDATE storage SET retention_generation=retention_generation+1, expired_through=max(expired_through,(SELECT max(position) FROM victims)),
                    high=high+(high=(SELECT max(position) FROM victims)),retention_cutoff=$cut
                """, ("$cut", cutoff.UtcTicks));
            update.ExecuteNonQuery();
            using var collect = Prepare(tx, """
                DELETE FROM catalogs WHERE revision IS NOT (SELECT active_revision FROM storage)
                AND NOT EXISTS (SELECT 1 FROM reports WHERE reports.revision=catalogs.revision)
                """);
            collect.ExecuteNonQuery();
            using var remember = Prepare(tx, "INSERT INTO expired SELECT position FROM victims");
            remember.ExecuteNonQuery();
            OnRetaining?.Invoke();
        }
        token.ThrowIfCancellationRequested();
        // Keep recent tombstones and their retry digests. Older opaque references
        // become unknown. The durable position frontier never forgets expiration.
        using var compact = tx.Connection!.CreateCommand();
        compact.Transaction = tx;
        compact.CommandText = """
            CREATE TEMP TABLE forgotten AS SELECT position FROM expired ORDER BY position DESC LIMIT -1 OFFSET 4096;
            DELETE FROM batches WHERE last_position IN (SELECT position FROM forgotten);
            DELETE FROM identities WHERE position IN (SELECT position FROM forgotten);
            DELETE FROM expired WHERE position IN (SELECT position FROM forgotten);
            DELETE FROM recorder_markers WHERE id < (SELECT max(id) FROM recorder_markers);
            DELETE FROM coverage WHERE rowid IN (SELECT rowid FROM coverage ORDER BY rowid DESC LIMIT -1 OFFSET 4096);
            """;
        compact.ExecuteNonQuery();
        CompactGaps(tx);
        using var free = Prepare(tx, "SELECT page_size*freelist_count FROM pragma_page_size,pragma_freelist_count");
        return new(removed, more, available, new(0, 0, (long)free.ExecuteScalar()!));
    }
}
