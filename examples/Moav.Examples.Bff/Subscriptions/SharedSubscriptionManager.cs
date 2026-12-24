using Moav.Client;
using Moav.Contracts.History;
using Moav.Contracts.Identity;
using Moav.Contracts.Subscriptions;

namespace Moav.Examples.Bff.Subscriptions;

/// <summary>
/// Optional reference-counted sharing of live subscriptions over one long-lived <see cref="ICommunicationClient"/>
/// (ADR-011). Consumers with equivalent selections and delivery, quality, snapshot and recovery settings share one upstream
/// subscription; each gets its own bounded queue.
/// </summary>
/// <remarks>
/// A late consumer that asked for a snapshot joins only while the boundary and every later batch are still retained;
/// otherwise it gets an independent upstream, which further newcomers can share. Without a snapshot it always joins and
/// starts at the join point. Thread-safe. The client is not owned: connect it first and dispose it after the manager.
/// </remarks>
public sealed class SharedSubscriptionManager : IAsyncDisposable
{
    private readonly ICommunicationClient client;
    private readonly Dictionary<SharingKey, SharedUpstream> joinable = [];

    // Includes entries that no longer accept consumers and those still releasing upstream.
    private readonly HashSet<SharedUpstream> entries = [];
    private Task? disposal;

    /// <summary>Creates a manager over <paramref name="client"/>.</summary>
    public SharedSubscriptionManager(ICommunicationClient client, SharedSubscriptionManagerOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(client);
        this.client = client;
        QueueCapacity = (options ?? new()).QueueCapacity;
        ArgumentOutOfRangeException.ThrowIfLessThan(QueueCapacity, 1, nameof(options));
    }

    /// <summary>Upstream subscriptions pending, active or being released.</summary>
    public int EntryCount => Locked(() => entries.Count);

    /// <summary>Open leases, including pending acquisitions.</summary>
    public int LeaseCount => Locked(() => entries.Sum(entry => entry.LeaseCount));

    /// <summary>Items held for open leases and for initializing late consumers.</summary>
    public int QueuedEventCount => Locked(() => entries.Sum(entry => entry.QueuedCount));

    internal Lock Gate { get; } = new();

    internal int QueueCapacity { get; }

    internal int ReplayCapacity => Math.Max(1, QueueCapacity / 2);

    /// <summary>
    /// Leases signal streams. <see cref="SignalSubscriptionOptions.SubscriptionId"/>, the buffer capacity and the overflow
    /// policy belong to the manager and must be unset. Cancelling stops only this acquisition.
    /// </summary>
    public Task<SharedSubscription<SignalSnapshot, SignalBatch>> AcquireSignalsAsync(
        IReadOnlyList<StreamKey> streams,
        SignalSubscriptionOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(streams);
        options ??= new();
        if (options.SubscriptionId is not null || options.BufferCapacity is not null || options.OverflowPolicy is not null)
        {
            throw new ArgumentException("The subscription ID, buffer capacity and overflow policy belong to the manager.", nameof(options));
        }

        var canonical = SharingKey.Canonicalize(streams);
        var key = SharingKey.Create(StreamKind.Signals, canonical, options.Delivery, options.IntervalMs, options.QualityPolicy, options.IncludeSnapshot, options.Recovery);

        // A lost batch must end the upstream visibly, never be dropped under it.
        var upstream = options with { OverflowPolicy = SubscriptionOverflowPolicy.Fault };
        return AcquireAsync<SignalSnapshot, SignalBatch>(
            key,
            async token => new SignalHandle(await client.SubscribeSignalsAsync(canonical, upstream, token).ConfigureAwait(false)),
            cancellationToken);
    }

    /// <summary>Leases report streams. The request's subscription ID must be empty. Cancelling stops only this acquisition.</summary>
    public Task<SharedSubscription<ReportSnapshot, ReportBatch>> AcquireReportsAsync(
        SubscribeReportsRequest request,
        RecoveryOptions? recovery = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (!string.IsNullOrEmpty(request.SubscriptionId))
        {
            throw new ArgumentException("The subscription ID belongs to the manager.", nameof(request));
        }

        recovery ??= new();
        var canonical = SharingKey.Canonicalize(request.Streams.Select(s => new StreamKey(s.ProviderId, s.EntityId, s.ReportId)));
        var key = SharingKey.Create(StreamKind.Reports, canonical, request.Delivery, request.IntervalMs, request.QualityPolicy, request.IncludeSnapshot, recovery);
        var upstream = request with { Streams = [.. canonical.Select(s => new ReportKey(s.ProviderId, s.EntityId, s.Id))] };
        return AcquireAsync<ReportSnapshot, ReportBatch>(
            key,
            async token => new ReportHandle(await client.SubscribeReportsAsync(upstream, recovery, token).ConfigureAwait(false)),
            cancellationToken);
    }

    /// <summary>
    /// Closes every lease, fails pending acquisitions and releases every upstream. Idempotent; all calls complete once the
    /// releases have finished.
    /// </summary>
    public ValueTask DisposeAsync()
    {
        SharedUpstream[] stopping;
        lock (Gate)
        {
            if (disposal is not null)
            {
                return new(disposal);
            }

            stopping = [.. entries];
            var error = new ObjectDisposedException(nameof(SharedSubscriptionManager));
            foreach (var entry in stopping)
            {
                entry.Shutdown(error);
            }

            disposal = Task.WhenAll(stopping.Select(entry => entry.Run));
        }

        foreach (var entry in stopping)
        {
            entry.Stop();
        }

        return new(disposal);
    }

    /// <summary>The entry stops accepting consumers. Under <see cref="Gate"/>.</summary>
    internal void Forget(SharingKey key, SharedUpstream entry)
    {
        if (joinable.TryGetValue(key, out var current) && ReferenceEquals(current, entry))
        {
            joinable.Remove(key);
        }
    }

    /// <summary>The entry finished releasing.</summary>
    internal void Remove(SharedUpstream entry)
    {
        lock (Gate)
        {
            entries.Remove(entry);
        }
    }

    private async Task<SharedSubscription<TSnapshot, TBatch>> AcquireAsync<TSnapshot, TBatch>(
        SharingKey key,
        Func<CancellationToken, Task<UpstreamHandle<TSnapshot, TBatch>>> subscribe,
        CancellationToken cancellationToken)
        where TSnapshot : class
        where TBatch : class
    {
        cancellationToken.ThrowIfCancellationRequested();
        SharedUpstream<TSnapshot, TBatch> entry;
        SharedSubscription<TSnapshot, TBatch> lease;
        lock (Gate)
        {
            ObjectDisposedException.ThrowIf(disposal is not null, this);
            if (joinable.GetValueOrDefault(key) is SharedUpstream<TSnapshot, TBatch> { Joinable: true } existing)
            {
                entry = existing;
            }
            else
            {
                entry = new(this, key);
                joinable[key] = entry;
                entries.Add(entry);
                entry.Start(subscribe);
            }

            lease = entry.Join(QueueCapacity);
        }

        try
        {
            await entry.Ready.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
        catch
        {
            // Not awaited: a cancelled caller does not wait for the upstream call to unwind.
            _ = lease.DisposeAsync().AsTask();
            throw;
        }

        return lease;
    }

    private int Locked(Func<int> read)
    {
        lock (Gate)
        {
            return read();
        }
    }
}
