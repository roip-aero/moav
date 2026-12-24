using System.Net.ServerSentEvents;
using System.Runtime.CompilerServices;
using System.Threading.Channels;
using Moav.Client;
using Moav.Contracts.Identity;
using Moav.Contracts.Observations;
using Moav.Examples.Bff.Hosting;
using Moav.Examples.Bff.Subscriptions;
using SignalLease = Moav.Examples.Bff.Subscriptions.SharedSubscription<Moav.Client.SignalSnapshot, Moav.Contracts.Subscriptions.SignalBatch>;

namespace Moav.Examples.Bff.Downstream;

/// <summary>
/// One downstream consumer's live interest. The upstream subscription is shared and carries no snapshot, so equivalent
/// consumers always join it however late they arrive; each one gets its starting values from the current-state query.
/// </summary>
internal sealed class LiveSession(GatewayLink link, IReadOnlyList<StreamKey> streams, TimeSpan retryDelay)
{
    // Newest admission already sent per stream: queued batches older than a current-state query are dropped.
    private readonly Dictionary<StreamKey, (string Session, long Sequence, ReadingQuality Quality)> sent = [];
    private UpstreamState? reported;

    public Task<SignalLease> AcquireAsync(CancellationToken cancellationToken) =>
        link.Subscriptions.AcquireSignalsAsync(streams, new SignalSubscriptionOptions { IncludeSnapshot = false }, cancellationToken);

    /// <summary>Events until the consumer leaves or the application stops. Takes ownership of <paramref name="lease"/>.</summary>
    public async IAsyncEnumerable<SseItem<object>> RunAsync(
        SignalLease lease,
        CancellationToken stopping,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        // Small: a slow consumer backs up into its own lease queue, never into anyone else's.
        var output = Channel.CreateBounded<SseItem<object>>(8);
        // Stopping the application ends the pump, which completes the response normally.
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, stopping);
        var pump = PumpAsync(lease, output.Writer, stop.Token);
        try
        {
            await foreach (var item in output.Reader.ReadAllAsync(cancellationToken).ConfigureAwait(false))
            {
                yield return item;
            }
        }
        finally
        {
            await stop.CancelAsync().ConfigureAwait(false);
            await pump.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        }
    }

    private async Task PumpAsync(SignalLease first, ChannelWriter<SseItem<object>> output, CancellationToken cancellationToken)
    {
        SignalLease? lease = first;
        try
        {
            while (true)
            {
                try
                {
                    lease ??= await AcquireAsync(cancellationToken).ConfigureAwait(false);
                    await ForwardAsync(lease, output, cancellationToken).ConfigureAwait(false);
                    return;
                }
                catch (SharedSubscriptionOverflowException)
                {
                    await StateAsync(output, UpstreamState.Gap, cancellationToken).ConfigureAwait(false);
                }
                catch (MoavSubscriptionException error) when (error.Rejections.Count > 0)
                {
                    await StateAsync(output, UpstreamState.Ended, cancellationToken).ConfigureAwait(false);
                    return;
                }
                catch (Exception error) when (error is MoavException or InvalidOperationException)
                {
                    // The upstream failed or is not connected yet. Keep the interest and try again.
                    await StateAsync(output, UpstreamState.Stale, cancellationToken).ConfigureAwait(false);
                    await Task.Delay(retryDelay, cancellationToken).ConfigureAwait(false);
                }

                if (lease is not null)
                {
                    await lease.DisposeAsync().ConfigureAwait(false);
                    lease = null;
                }
            }
        }
        catch (Exception error) when (error is not OperationCanceledException)
        {
            // Unexpected: fail the response so that it is logged, rather than ending it as if nothing happened.
            output.TryComplete(error);
        }
        finally
        {
            if (lease is not null)
            {
                await lease.DisposeAsync().ConfigureAwait(false);
            }

            output.TryComplete();
        }
    }

    private async Task ForwardAsync(SignalLease lease, ChannelWriter<SseItem<object>> output, CancellationToken cancellationToken)
    {
        await StateAsync(output, UpstreamState.Live, cancellationToken).ConfigureAwait(false);
        await CurrentAsync(output, cancellationToken).ConfigureAwait(false);
        await foreach (var item in lease.ReadAllAsync(cancellationToken).ConfigureAwait(false))
        {
            switch (item.Kind)
            {
                case SharedEventKind.Batch:
                    var descriptors = await DescriptorsAsync(cancellationToken).ConfigureAwait(false);
                    var readings = item.Batch!.Observations
                        .Select(o => (Signal: o, Reading: Transformation.ToReading(o, descriptors.GetValueOrDefault((o.ProviderId, o.SignalId)))))
                        .Where(item => Advance(item.Signal, item.Reading, current: false))
                        .Select(item => item.Reading)
                        .ToArray();
                    await ReadingsAsync(output, readings, cancellationToken).ConfigureAwait(false);
                    break;
                case SharedEventKind.Interrupted:
                    await StateAsync(output, UpstreamState.Stale, cancellationToken).ConfigureAwait(false);
                    break;
                case SharedEventKind.Resumed:
                    await StateAsync(output, UpstreamState.Live, cancellationToken).ConfigureAwait(false);
                    await CurrentAsync(output, cancellationToken).ConfigureAwait(false);
                    break;
            }
        }
    }

    private async Task CurrentAsync(ChannelWriter<SseItem<object>> output, CancellationToken cancellationToken)
    {
        var descriptors = await DescriptorsAsync(cancellationToken).ConfigureAwait(false);
        var current = await link.Client.QueryCurrentSignalsAsync(streams, cancellationToken).ConfigureAwait(false);
        var readings = current.Items
            .Where(state => state.Latest is not null)
            .Select(state => (Signal: state.Latest!, Reading: Transformation.ToReading(state.Latest!,
                descriptors.GetValueOrDefault((state.ProviderId, state.SignalId)), state.Freshness)))
            .Where(item => Advance(item.Signal, item.Reading, current: true))
            .Select(item => item.Reading)
            .ToArray();
        await ReadingsAsync(output, readings, cancellationToken).ConfigureAwait(false);
    }

    private bool Advance(SignalObservation signal, ReadingDto reading, bool current)
    {
        var stream = new StreamKey(signal.ProviderId, signal.EntityId, signal.SignalId);
        var sequence = signal.IngestionSequence;
        if (sent.TryGetValue(stream, out var last) && last.Session == signal.GatewaySessionId)
        {
            // Only a current-state query can revise freshness at the same admission.
            if (last.Sequence > sequence || (last.Sequence == sequence && (!current || last.Quality == reading.Quality)))
            {
                return false;
            }
        }

        sent[stream] = (signal.GatewaySessionId, sequence, reading.Quality);
        return true;
    }

    // Revalidated by ETag, so a catalog change is picked up without refetching an unchanged one.
    private async Task<Dictionary<(string, string), Contracts.Catalog.SignalDescriptor>> DescriptorsAsync(CancellationToken cancellationToken)
    {
        var catalog = await link.Client.GetCatalogAsync(cancellationToken: cancellationToken).ConfigureAwait(false);
        return catalog.Signals.ToDictionary(signal => (signal.ProviderId, signal.Id));
    }

    // Changes only: retries during an outage must not repeat the same state.
    private async ValueTask StateAsync(ChannelWriter<SseItem<object>> output, UpstreamState state, CancellationToken cancellationToken)
    {
        if (reported != state)
        {
            reported = state;
            await output.WriteAsync(new(new UpstreamDto(state), "upstream"), cancellationToken).ConfigureAwait(false);
        }
    }

    private static ValueTask ReadingsAsync(ChannelWriter<SseItem<object>> output, ReadingDto[] readings, CancellationToken cancellationToken) =>
        readings.Length == 0 ? ValueTask.CompletedTask : output.WriteAsync(new(new ReadingsDto(readings), "readings"), cancellationToken);
}
