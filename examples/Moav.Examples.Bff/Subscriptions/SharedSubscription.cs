using System.Threading.Channels;
using Moav.Client;

namespace Moav.Examples.Bff.Subscriptions;

/// <summary>
/// One consumer's lease on an upstream subscription, with its own bounded queue. Disposing it releases only this
/// reference; the last release unsubscribes upstream.
/// </summary>
public sealed class SharedSubscription<TSnapshot, TBatch> : IAsyncDisposable
    where TSnapshot : class
    where TBatch : class
{
    private readonly Channel<SharedEvent<TSnapshot, TBatch>> queue;
    private readonly SharedUpstream<TSnapshot, TBatch> upstream;
    private readonly Lock sync = new();
    private Task? disposal;
    private Exception? failure;

    internal SharedSubscription(SharedUpstream<TSnapshot, TBatch> upstream, int capacity)
    {
        this.upstream = upstream;
        queue = Channel.CreateBounded<SharedEvent<TSnapshot, TBatch>>(capacity);
    }

    /// <summary>SDK subscription ID of the upstream. Leases with the same value share it.</summary>
    public string UpstreamSubscriptionId => upstream.SubscriptionId;

    /// <summary>Current status of the upstream handle, for health reporting.</summary>
    public SubscriptionStatus UpstreamStatus => upstream.Status;

    /// <summary>
    /// Why the lease was closed: <see cref="SharedSubscriptionOverflowException"/> or the upstream's failure. Null while
    /// open and after disposal or manager shutdown.
    /// </summary>
    public Exception? Failure => Volatile.Read(ref failure);

    internal int Queued => queue.Reader.Count;

    /// <summary>
    /// Queued items in order. Ends after disposal or manager shutdown; throws <see cref="Failure"/> once the items queued
    /// before it were read. Concurrent readers compete for items.
    /// </summary>
    public IAsyncEnumerable<SharedEvent<TSnapshot, TBatch>> ReadAllAsync(CancellationToken cancellationToken = default) =>
        queue.Reader.ReadAllAsync(cancellationToken);

    /// <summary>Idempotent. The last release completes once the upstream was released.</summary>
    public ValueTask DisposeAsync()
    {
        lock (sync)
        {
            disposal ??= upstream.LeaveAsync(this);
            return new(disposal);
        }
    }

    internal bool TryWrite(SharedEvent<TSnapshot, TBatch> item) => queue.Writer.TryWrite(item);

    internal void Fail(Exception error)
    {
        Volatile.Write(ref failure, error);
        queue.Writer.TryComplete(error);
    }

    /// <summary>Drops whatever is queued and ends enumeration.</summary>
    internal void Close()
    {
        queue.Writer.TryComplete();
        while (queue.Reader.TryRead(out _))
        {
        }
    }
}
