using System.Collections.Immutable;
using Microsoft.Extensions.Options;
using Moav.Application.Requests.Abstractions;
using Moav.Contracts.Requests;
using Moav.Gateway.Composition;
using Moav.Infrastructure.Sqlite.Requests;

namespace Moav.Gateway.Runtime;

/// <summary>
/// The gateway's request ledger. It opens <c>Requests:Path</c> on first use and tries again after a failed open, so an
/// unavailable or foreign file closes only request features. Nothing is ever deleted or replaced.
/// <para>Every connection lives inside one call, so a ledger with no running call holds no handle on the file
/// (<see cref="DrainAsync"/>).</para>
/// </summary>
internal sealed partial class GatewayLedger(IOptions<RequestOptions> options, ILogger<GatewayLedger> logger) : IRequestLedger
{
    private readonly Lock gate = new();
    private SqliteRequestLedger? ledger;
    private volatile bool unavailable;
    private TaskCompletionSource? idle;
    private int calls;
    private bool closed;

    /// <summary>False while the most recent use failed.</summary>
    public bool Available => !unavailable;

    /// <summary>Test seam: runs inside a call, before it reaches the file.</summary>
    internal Func<Task>? BeforeCallForTests { get; set; }

    /// <summary>Completes once no call is running.</summary>
    /// <param name="close">Also refuse further calls, which then fail as unavailable. Never reopened.</param>
    /// <param name="cancellationToken">Ends the wait, not the running calls.</param>
    public Task DrainAsync(bool close, CancellationToken cancellationToken)
    {
        lock (gate)
        {
            closed |= close;
            if (calls == 0)
            {
                return Task.CompletedTask;
            }

            idle ??= new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            return idle.Task.WaitAsync(cancellationToken);
        }
    }

    public Task<StoredRequest?> FindByKeyAsync(string idempotencyKey, CancellationToken cancellationToken) =>
        UseAsync(l => l.FindByKeyAsync(idempotencyKey, cancellationToken));

    public Task<AdmissionResult> AdmitAsync(NewRequest request, int maximumPending, CancellationToken cancellationToken) =>
        UseAsync(l => l.AdmitAsync(request, maximumPending, cancellationToken));

    public Task<TransitionResult> TransitionAsync(RequestTransition transition, CancellationToken cancellationToken) =>
        UseAsync(l => l.TransitionAsync(transition, cancellationToken));

    public Task<TransitionResult> RecordProgressAsync(RequestProgressUpdate update, CancellationToken cancellationToken) =>
        UseAsync(l => l.RecordProgressAsync(update, cancellationToken));

    public Task RecordLateEvidenceAsync(LateEvidence evidence, CancellationToken cancellationToken) =>
        UseAsync(async l =>
        {
            // A single dispatcher serializes retries for this request. A prior attempt may have
            // committed even if the caller never observed success.
            var existing = await l.ReadLateEvidenceAsync(evidence.RequestId, cancellationToken).ConfigureAwait(false);
            if (!existing.Contains(evidence))
            {
                await l.RecordLateEvidenceAsync(evidence, cancellationToken).ConfigureAwait(false);
            }

            return true;
        });

    public Task<StoredRequest?> GetAsync(string requestId, CancellationToken cancellationToken) =>
        UseAsync(l => l.GetAsync(requestId, cancellationToken));

    public Task<RequestLedgerPage<StoredRequest>> QueryAsync(RequestQuery query, CancellationToken cancellationToken) =>
        UseAsync(l => l.QueryAsync(query, cancellationToken));

    public Task<RequestLedgerPage<RequestEvent>?> ReadEventsAsync(
        string requestId, int limit, string? cursor, CancellationToken cancellationToken) =>
        UseAsync(l => l.ReadEventsAsync(requestId, limit, cursor, cancellationToken));

    public Task<ImmutableArray<StoredRequest>> ReadUnresolvedAsync(long afterSequence, int limit, CancellationToken cancellationToken) =>
        UseAsync(l => l.ReadUnresolvedAsync(afterSequence, limit, cancellationToken));

    public Task<int> PurgeAsync(DateTimeOffset completedBefore, int maximum, CancellationToken cancellationToken) =>
        UseAsync(l => l.PurgeAsync(completedBefore, maximum, cancellationToken));

    private async Task<T> UseAsync<T>(Func<SqliteRequestLedger, Task<T>> call)
    {
        lock (gate)
        {
            if (closed)
            {
                throw new RequestLedgerUnavailableException("The request ledger is closed.");
            }

            calls++;
        }

        try
        {
            if (BeforeCallForTests is { } before)
            {
                await before().ConfigureAwait(false);
            }

            var result = await call(Open()).ConfigureAwait(false);
            unavailable = false;
            return result;
        }
        catch (RequestLedgerUnavailableException error)
        {
            if (!unavailable)
            {
                unavailable = true;
                LogUnavailable(logger, (error.InnerException ?? error).GetType().Name);
            }

            throw;
        }
        finally
        {
            lock (gate)
            {
                if (--calls == 0)
                {
                    idle?.TrySetResult();
                    idle = null;
                }
            }
        }
    }

    private SqliteRequestLedger Open()
    {
        lock (gate)
        {
            try
            {
                return ledger ??= new SqliteRequestLedger(options.Value.Path);
            }
            catch (Exception error) when (error is NotSupportedException or IOException or UnauthorizedAccessException)
            {
                throw new RequestLedgerUnavailableException("The request ledger is unavailable.", error);
            }
        }
    }

    [LoggerMessage(Level = LogLevel.Error, Message = "Request ledger degraded: operation failed ({Failure}), request admission is closed")]
    private static partial void LogUnavailable(ILogger logger, string failure);
}
