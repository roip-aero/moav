using System.Collections.Concurrent;
using System.Diagnostics.CodeAnalysis;
using System.Threading.Channels;
using Moav.Contracts.Requests;

namespace Moav.Application.Requests.Notifications;

/// <summary>One committed revision with the identity that subscriptions filter on. Carries no input or result.</summary>
public sealed record RequestNotification(string RequestId, string OperationId, string? CorrelationId, RequestEvent Committed);

/// <summary>What a subscription wants to hear about. The caller validates that exactly one filter is used.</summary>
public sealed record RequestNotificationFilter(
    IReadOnlySet<string>? RequestIds = null,
    IReadOnlySet<string>? CorrelationIds = null,
    bool All = false)
{
    /// <summary>True when <paramref name="notification"/> is selected.</summary>
    public bool Matches(RequestNotification notification)
    {
        ArgumentNullException.ThrowIfNull(notification);
        return All
            || RequestIds?.Contains(notification.RequestId) == true
            || (notification.CorrelationId is { } correlation && CorrelationIds?.Contains(correlation) == true);
    }
}

/// <summary>
/// Fans committed revisions out to bounded per-subscription queues. Publishing never waits for a consumer: a full queue
/// marks its subscription overflowed, and the consumer reports the discontinuity and reconciles through queries.
/// </summary>
public sealed class RequestNotificationBroker
{
    private readonly ConcurrentDictionary<RequestNotificationSubscription, byte> subscriptions = new();

    /// <summary>Registered subscriptions.</summary>
    public int Count => subscriptions.Count;

    /// <summary>Registers a queue of at most <paramref name="capacity"/> undelivered notifications.</summary>
    public RequestNotificationSubscription Subscribe(RequestNotificationFilter filter, int capacity)
    {
        ArgumentNullException.ThrowIfNull(filter);
        ArgumentOutOfRangeException.ThrowIfLessThan(capacity, 1);
        var subscription = new RequestNotificationSubscription(filter, capacity);
        subscriptions.TryAdd(subscription, 0);
        return subscription;
    }

    /// <summary>Removes and seals a subscription.</summary>
    public void Unsubscribe(RequestNotificationSubscription subscription)
    {
        ArgumentNullException.ThrowIfNull(subscription);
        subscriptions.TryRemove(subscription, out _);
        subscription.Seal();
    }

    /// <summary>Offers a notification to every matching subscription. Never blocks.</summary>
    public void Publish(RequestNotification notification)
    {
        ArgumentNullException.ThrowIfNull(notification);
        foreach (var (subscription, _) in subscriptions)
        {
            if (subscription.Filter.Matches(notification))
            {
                subscription.Offer(notification);
            }
        }
    }
}

/// <summary>The bounded queue of one subscriber, read by one consumer.</summary>
public sealed class RequestNotificationSubscription
{
    private readonly Lock gate = new();
    private readonly Channel<RequestNotification> queue;
    private long lost;
    private bool closed;
    private volatile bool overflowed;

    internal RequestNotificationSubscription(RequestNotificationFilter filter, int capacity)
    {
        Filter = filter;
        queue = Channel.CreateBounded<RequestNotification>(new BoundedChannelOptions(capacity) { SingleReader = false });
    }

    /// <summary>The selection.</summary>
    public RequestNotificationFilter Filter { get; }

    /// <summary>True once a notification did not fit. The subscription delivers nothing reliable afterwards.</summary>
    public bool Overflowed => overflowed;

    /// <summary>Completes with false once the queue is closed and empty.</summary>
    public ValueTask<bool> WaitAsync(CancellationToken cancellationToken) => queue.Reader.WaitToReadAsync(cancellationToken);

    /// <summary>Takes the oldest queued notification.</summary>
    public bool TryRead([NotNullWhen(true)] out RequestNotification? notification) => queue.Reader.TryRead(out notification);

    /// <summary>
    /// Stops accepting notifications, discards the queue and returns how many notifications this call and earlier overflow
    /// left undelivered. A later call returns zero.
    /// </summary>
    public long Seal()
    {
        lock (gate)
        {
            if (closed)
            {
                return 0;
            }

            closed = true;
            queue.Writer.TryComplete();
            var total = lost;
            while (queue.Reader.TryRead(out _))
            {
                total++;
            }

            return total;
        }
    }

    internal void Offer(RequestNotification notification)
    {
        lock (gate)
        {
            if (closed)
            {
                return;
            }

            if (overflowed)
            {
                lost++;
            }
            else if (!queue.Writer.TryWrite(notification))
            {
                overflowed = true;
                lost++;
                queue.Writer.TryComplete();
            }
        }
    }
}
