using Moav.Client.Internal;
using Moav.Contracts.Catalog;
using Moav.Contracts.History;
using Moav.Contracts.Identity;
using Moav.Contracts.Subscriptions;

namespace Moav.Client;

/// <summary>SnapshotRequired indicates that the old checkpoint was unusable. The new snapshot is authoritative.</summary>
public sealed record RecoveryOutcome(HistoryPosition? Checkpoint, bool Complete, bool SnapshotRequired, string? Reason);

public enum RecoveryMode { Snapshot, LiveOnly, HistoricalBackfill }

/// <summary>HistoricalBackfill requires a positive receipt-time window. BufferCapacity limits pending live
/// observations. Checkpoint optionally overrides the committed baseline captured on first subscription.
/// After a reconnect the reader first gets any batches it had not yet read from before the outage, then the recovered
/// history (BatchSequence 0), then live batches of the new generation (BatchSequence restarting above 0).</summary>
public sealed record RecoveryOptions(RecoveryMode Mode = RecoveryMode.Snapshot, TimeSpan? Duration = null, int BufferCapacity = 1024, HistoryPosition? Checkpoint = null);

public sealed partial class CommunicationClient
{
    public Task<IReportSubscription> SubscribeReportsAsync(SubscribeReportsRequest request, CancellationToken cancellationToken = default) =>
        SubscribeReportsAsync(request, new RecoveryOptions(), cancellationToken);

    public async Task<IReportSubscription> SubscribeReportsAsync(SubscribeReportsRequest request, RecoveryOptions recovery, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        var keys = request.Streams.Select(k => new StreamKey(k.ProviderId, k.EntityId, k.ReportId)).ToArray();
        return (IReportSubscription)await SubscribeCoreAsync(new(request.SubscriptionId, keys, request.Delivery, request.IntervalMs, request.QualityPolicy, request.IncludeSnapshot), null, null, cancellationToken, true, recovery).ConfigureAwait(false);
    }

    private async Task<SubscriptionAck> SendSelectionAsync(SignalSubscription handle, SubscribeSignalsRequest request, bool update, CancellationToken token)
    {
        var id = handle.WireId;
        if (!handle.Reports)
        {
            return update ? await InvokeAsync<SubscriptionAck>(handle, HubNames.UpdateSignalSubscription,
                new UpdateSignalSubscriptionRequest(id, request.Streams, request.Delivery, request.IntervalMs, request.QualityPolicy, request.IncludeSnapshot), token).ConfigureAwait(false)
                : await InvokeAsync<SubscriptionAck>(handle, HubNames.SubscribeSignals, request with { SubscriptionId = id }, token).ConfigureAwait(false);
        }
        var keys = request.Streams.Select(k => new ReportKey(k.ProviderId, k.EntityId, k.Id)).ToArray();
        var ack = update
            ? await InvokeAsync<ReportSubscriptionAck>(handle, HubNames.UpdateReportSubscription,
                new UpdateReportSubscriptionRequest(id, keys, request.Delivery, request.IntervalMs, request.QualityPolicy, request.IncludeSnapshot), token).ConfigureAwait(false)
            : await InvokeAsync<ReportSubscriptionAck>(handle, HubNames.SubscribeReports,
                new SubscribeReportsRequest(id, keys, request.Delivery, request.IntervalMs, request.QualityPolicy, request.IncludeSnapshot), token).ConfigureAwait(false);
        return new(ack.GatewaySessionId, ack.Generation, ack.SubscriptionId, ack.Revision, ack.Accepted, ack.Effective,
            ack.Rejections.Select(r => new StreamRejection(new(r.Stream.ProviderId, r.Stream.EntityId, r.Stream.ReportId), r.Code, r.Detail)).ToArray());
    }

    internal async Task ReplaceAsync(SignalSubscription handle, SubscribeSignalsRequest request, CancellationToken token)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(token, handle.Ended.Token, lifetime.Token, EpochEndedToken());
        await handle.Changes.WaitAsync(linked.Token).ConfigureAwait(false);
        try
        {
            handle.SetReplacement(request);
            try
            {
                await ApplySelectionAsync(handle, request, true, linked.Token).ConfigureAwait(false);
            }
            catch (MoavSubscriptionException)
            {
                throw;
            }
            catch (Exception ex)
            {
                if (!linked.IsCancellationRequested || token.IsCancellationRequested)
                {
                    Close(handle, SubscriptionStatus.Faulted, ex);
                    _ = StartRelease(handle);
                }
                throw;
            }
            finally
            {
                handle.SetReplacement(null);
            }
        }
        finally
        {
            handle.Changes.Release();
        }
    }

    private async Task RestoreAsync(SignalSubscription handle, CatalogManifest catalog, long verifiedEpoch, string transport, CancellationToken ended)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(handle.Ended.Token, lifetime.Token, ended);
        var token = linked.Token;
        try
        {
            await handle.Changes.WaitAsync(token).ConfigureAwait(false);
            try
            {
                await handle.InvocationSettled.WaitAsync(token).ConfigureAwait(false);
                token.ThrowIfCancellationRequested();
                var removed = handle.Streams.Where(k =>
                    (k.EntityId != null && !catalog.Entities.Any(e => e.Id == k.EntityId && e.ProviderId == k.ProviderId)) ||
                    !(handle.Reports ? catalog.Reports.Any(r => r.Id == k.Id && r.ProviderId == k.ProviderId)
                        : catalog.Signals.Any(s => s.Id == k.Id && s.ProviderId == k.ProviderId)))
                    .Select(k => new StreamRejection(k, "STREAM_REMOVED", "Stream removed from the catalog.")).ToArray();
                if (removed.Length != 0)
                {
                    throw new MoavSubscriptionException(handle.SubscriptionId, "STREAM_REMOVED", "Selection removed from the catalog.", removed);
                }

                var previous = handle.WireId;
                if (!handle.Resume(verifiedEpoch, transport))
                {
                    return;
                }

                try
                {
                    wireRoutes.TryRemove(previous, out _);
                    wireRoutes[handle.WireId] = handle;
                    token.ThrowIfCancellationRequested();
                    await ApplySelectionAsync(handle, handle.Request, false, token).ConfigureAwait(false);
                    if (handle.Recovery.Mode == RecoveryMode.HistoricalBackfill)
                    {
                        await handle.BackfillAsync(time, options.RequestTimeout, token).ConfigureAwait(false);
                    }
                }
                finally
                {
                    handle.EndInvocation();
                }
            }
            finally
            {
                handle.Changes.Release();
            }
        }
        catch (Exception error)
        {
            if (!token.IsCancellationRequested && verifiedEpoch == Interlocked.Read(ref epoch))
            {
                Close(handle, SubscriptionStatus.Faulted, error);
                _ = StartRelease(handle);
            }
        }
    }

    private async Task ApplySelectionAsync(SignalSubscription handle, SubscribeSignalsRequest request, bool update, CancellationToken token)
    {
        var result = await SendSelectionAsync(handle, request, update, token).ConfigureAwait(false);
        if (result.SubscriptionId != handle.WireId || result.GatewaySessionId != ConnectedSystemInfo?.GatewaySessionId)
        {
            throw new MoavConnectionException("Unexpected subscription identity.");
        }

        if (!result.Accepted)
        {
            throw new MoavSubscriptionException(handle.SubscriptionId, result.Rejections.Count > 0 ? result.Rejections[0].Code : "REJECTED", "Selection rejected.", result.Rejections);
        }

        await orderings.GetValue(handle.Connection, _ => throw new MoavConnectionException("Missing ordering.")).WhenDrainedAsync().WaitAsync(options.RequestTimeout, time, token).ConfigureAwait(false);
        if (await handle.ConfirmAsync(result with { SubscriptionId = handle.SubscriptionId }, options.RequestTimeout, time, token).ConfigureAwait(false) is { } error)
        {
            throw new MoavConnectionException(error);
        }

        await handle.SnapshotReady.WaitAsync(options.RequestTimeout, time, token).ConfigureAwait(false);
    }
}
