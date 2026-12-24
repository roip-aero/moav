using Moav.Contracts.Identity;
using Moav.Contracts.Observations;
using Moav.Contracts.Quality;
using Moav.Contracts.Subscriptions;

namespace Moav.Client;

/// <summary>Where a cached observation came from.</summary>
public enum CacheOrigin
{
    /// <summary>Delivered by the running gateway.</summary>
    Live,

    /// <summary>State the gateway restored from an earlier runtime.</summary>
    Restored,

    /// <summary>Read from committed history while recovering a subscription.</summary>
    Recovered,
}

/// <summary>A cached signal state with its provenance. It is never a substitute for a REST current read.</summary>
/// <param name="Stream">The stream.</param>
/// <param name="Latest">Latest observation received by the cache.</param>
/// <param name="LastValid">Last present, valid observation.</param>
/// <param name="Origin">Where <paramref name="Latest"/> came from.</param>
/// <param name="Stale">No live, connected subscription currently keeps the entry up to date.</param>
public sealed record CachedSignal(StreamKey Stream, SignalObservation Latest, SignalObservation? LastValid, CacheOrigin Origin, bool Stale);

/// <summary>
/// An optional cache of subscribed signal state with a finite capacity. It holds only streams somebody has an interest
/// in; when full, the least recently used entry is evicted (a use is its insertion or a successful
/// <see cref="TryGet"/>). Caches share nothing, within one client or across clients. Thread-safe.
/// </summary>
public interface ISignalCache : IAsyncDisposable
{
    /// <summary>Maximum number of entries.</summary>
    int Capacity { get; }

    /// <summary>Entries currently held.</summary>
    int Count { get; }

    /// <summary>
    /// Registers interest in <paramref name="streams"/> through a subscription the cache owns. Disposing the returned lease
    /// releases it; entries nobody else is interested in are removed. A lease whose connection was closed by
    /// <see cref="ICommunicationClient.DisconnectAsync"/> stays stale: dispose it and subscribe again.
    /// </summary>
    /// <param name="streams">Explicit streams.</param>
    /// <param name="recovery">Restoration after a reconnect; <see cref="RecoveryMode.LiveOnly"/> is not allowed.</param>
    /// <param name="cancellationToken">Cancellation.</param>
    Task<IAsyncDisposable> SubscribeAsync(IReadOnlyList<StreamKey> streams, RecoveryOptions? recovery = null, CancellationToken cancellationToken = default);

    /// <summary>The cached state of a stream, if one is held.</summary>
    bool TryGet(StreamKey stream, out CachedSignal? value);
}

public partial interface ICommunicationClient
{
    /// <summary>Creates a new, independent cache of this client. Its subscriptions end with the client.</summary>
    ISignalCache CreateSignalCache(int capacity);
}

public sealed partial class CommunicationClient
{
    /// <inheritdoc />
    public ISignalCache CreateSignalCache(int capacity)
    {
        ThrowIfDisposed();
        ArgumentOutOfRangeException.ThrowIfLessThan(capacity, 1);
        return new SignalCache(this, capacity);
    }

    internal sealed class SignalCache(CommunicationClient client, int capacity) : ISignalCache
    {
        private readonly Lock sync = new();
        private readonly Dictionary<StreamKey, Entry> entries = [];
        private readonly LinkedList<StreamKey> usage = new();
        private readonly HashSet<Lease> leases = [];
        private bool disposed;

        public int Capacity => capacity;

        public int Count
        {
            get
            {
                lock (sync)
                {
                    return entries.Count;
                }
            }
        }

        public async Task<IAsyncDisposable> SubscribeAsync(IReadOnlyList<StreamKey> streams, RecoveryOptions? recovery = null, CancellationToken cancellationToken = default)
        {
            ArgumentNullException.ThrowIfNull(streams);
            if (recovery?.Mode == RecoveryMode.LiveOnly)
            {
                throw new ArgumentException("A cache must refresh after recovery; LiveOnly cannot.", nameof(recovery));
            }

            var lease = new Lease(this, [.. streams]);
            lock (sync)
            {
                ObjectDisposedException.ThrowIf(disposed, this);
                leases.Add(lease);
            }

            try
            {
                var request = new SubscribeSignalsRequest(string.Empty, streams, DeliveryMode.Latest);
                var handle = await client.SubscribeCoreAsync(
                    request, 1, SubscriptionOverflowPolicy.DropOldest, cancellationToken, recovery: recovery, sink: item => Apply(lease, item)).ConfigureAwait(false);
                bool released;
                lock (sync)
                {
                    lease.Handle = handle;
                    released = !leases.Contains(lease);
                }

                if (released)
                {
                    await handle.DisposeAsync().ConfigureAwait(false);
                    throw new ObjectDisposedException(nameof(ISignalCache));
                }

                return lease;
            }
            catch
            {
                await ReleaseAsync(lease).ConfigureAwait(false);
                throw;
            }
        }

        public bool TryGet(StreamKey stream, out CachedSignal? value)
        {
            client.ThrowIfDisposed();
            Entry entry;
            ISignalSubscription?[] covering;
            lock (sync)
            {
                ObjectDisposedException.ThrowIf(disposed, this);
                if (!entries.TryGetValue(stream, out entry!))
                {
                    value = null;
                    return false;
                }

                usage.Remove(entry.Node);
                usage.AddLast(entry.Node);
                covering = [.. leases.Where(l => l.Streams.Contains(stream)).Select(l => l.Handle)];
            }

            // Outside the cache lock: the receive path takes the locks in the other order.
            var fresh = client.Status == ConnectionStatus.Connected && covering.Any(h => h?.Status == SubscriptionStatus.Live);
            value = new(stream, entry.Latest, entry.LastValid, entry.Origin, !fresh);
            return true;
        }

        public async ValueTask DisposeAsync()
        {
            Lease[] owned;
            lock (sync)
            {
                disposed = true;
                owned = [.. leases];
            }

            foreach (var lease in owned)
            {
                await ReleaseAsync(lease).ConfigureAwait(false);
            }
        }

        private async ValueTask ReleaseAsync(Lease lease)
        {
            ISignalSubscription? handle;
            lock (sync)
            {
                if (!leases.Remove(lease))
                {
                    return;
                }

                handle = lease.Handle;
                foreach (var stream in lease.Streams.Where(s => !leases.Any(other => other.Streams.Contains(s))))
                {
                    Remove(stream);
                }
            }

            if (handle is not null)
            {
                await handle.DisposeAsync().ConfigureAwait(false);
            }
        }

        /// <summary>Takes a snapshot or batch in the receive path of a lease's subscription.</summary>
        internal void Apply(object lease, object item)
        {
            lock (sync)
            {
                if (!leases.Contains((Lease)lease))
                {
                    return;
                }

                if (item is SignalSnapshot snapshot)
                {
                    foreach (var state in snapshot.States)
                    {
                        var stream = new StreamKey(state.ProviderId, state.EntityId, state.SignalId);
                        var held = entries.GetValueOrDefault(stream);
                        // Another lease may already hold something admitted after this snapshot's boundary.
                        if (held is not null && held.Latest.GatewaySessionId == snapshot.GatewaySessionId
                            && held.Latest.IngestionSequence > snapshot.BoundarySequence)
                        {
                            continue;
                        }

                        if (state.Latest is { } latest)
                        {
                            Put(stream, latest, state.LastValid, Origin(latest, recovered: false));
                        }
                        else
                        {
                            Remove(stream);
                        }
                    }

                    return;
                }

                var batch = (SignalBatch)item;
                foreach (var observation in batch.Observations)
                {
                    var stream = new StreamKey(observation.ProviderId, observation.EntityId, observation.SignalId);
                    var held = entries.GetValueOrDefault(stream);
                    if ((observation.Flags & (ObservationFlags.Duplicate | ObservationFlags.OutOfOrder)) != 0
                        || held is not null && !Newer(observation, held.Latest))
                    {
                        continue;
                    }

                    var valid = observation.Availability == Availability.Present && observation.Validity == Validity.Valid;
                    // Sequence zero marks occurrences recovered from history.
                    Put(stream, observation, valid ? observation : held?.LastValid, Origin(observation, batch.BatchSequence == 0));
                }
            }
        }

        private static bool Newer(SignalObservation next, SignalObservation held) =>
            next.GatewaySessionId == held.GatewaySessionId
                ? next.IngestionSequence > held.IngestionSequence
                : next.ReceivedTimestamp >= held.ReceivedTimestamp;

        private static CacheOrigin Origin(SignalObservation observation, bool recovered) =>
            observation.RestoredFrom is not null ? CacheOrigin.Restored : recovered ? CacheOrigin.Recovered : CacheOrigin.Live;

        private void Put(StreamKey stream, SignalObservation latest, SignalObservation? lastValid, CacheOrigin origin)
        {
            if (entries.TryGetValue(stream, out var held))
            {
                entries[stream] = held with { Latest = latest, LastValid = lastValid, Origin = origin };
                return;
            }

            while (entries.Count >= capacity)
            {
                Remove(usage.First!.Value);
            }

            entries[stream] = new(latest, lastValid, origin, usage.AddLast(stream));
        }

        private void Remove(StreamKey stream)
        {
            if (entries.Remove(stream, out var entry))
            {
                usage.Remove(entry.Node);
            }
        }

        private sealed record Entry(SignalObservation Latest, SignalObservation? LastValid, CacheOrigin Origin, LinkedListNode<StreamKey> Node);

        internal sealed class Lease(SignalCache cache, HashSet<StreamKey> streams) : IAsyncDisposable
        {
            public HashSet<StreamKey> Streams => streams;

            public ISignalSubscription? Handle { get; set; }

            public ValueTask DisposeAsync() => cache.ReleaseAsync(this);
        }
    }
}
