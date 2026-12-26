using Moav.Application.History.Contracts;
using Moav.Application.History.Models;

namespace Moav.Application.History.Maintenance;

public sealed class HistoryMaintenance(IHistoryMaintenance store, TimeProvider timeProvider,
    Func<StorageAccounting, bool>? underPressure = null, int batchSize = 10_000)
{
    public const long BudgetBytes = 10L * 1024 * 1024 * 1024;

    private static bool OverBudget(StorageAccounting usage) =>
        usage.DatabaseBytes + usage.WalBytes - usage.ReusableBytes > BudgetBytes;

    public async Task<RetentionResult> CheckAsync(CancellationToken cancellationToken)
    {
        var now = timeProvider.GetUtcNow();
        var request = new RetentionRequest(now.AddHours(-1), batchSize);
        int total = 0;
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var started = timeProvider.GetTimestamp();
            var result = await store.ApplyRetentionAsync(request, cancellationToken).ConfigureAwait(false);
            total = checked(total + result.Removed);
            if (!request.UnderPressure && result.HasMore)
            {
                // A backlog, as after a restart, takes many batches, each holding the writer for seconds. Leave the
                // recorder the writer for as long again, or its queue overflows and history is lost.
                await Task.Delay(timeProvider.GetElapsedTime(started), timeProvider, cancellationToken).ConfigureAwait(false);
                continue;
            }
            if (result.Available == null || result.Available.From > now ||
                (request.UnderPressure && !result.HasMore) || !(underPressure ?? OverBudget)(result.Accounting))
            {
                return result with { Removed = total };
            }
            request = new(now.AddTicks(1), batchSize, UnderPressure: true);
        }
    }

    public async Task RunAsync(CancellationToken cancellationToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromMinutes(1), timeProvider);
        do
        {
            await CheckAsync(cancellationToken).ConfigureAwait(false);
        }
        while (await timer.WaitForNextTickAsync(cancellationToken).ConfigureAwait(false));
    }
}
