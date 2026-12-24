namespace Moav.Client;

/// <summary>Configuration of one <see cref="CommunicationClient"/>. Each client owns its own copy; there is no global state.</summary>
public sealed class CommunicationClientOptions
{
    // System timers reserve uint.MaxValue milliseconds for an infinite wait.
    internal static readonly TimeSpan MaxTimerDelay = TimeSpan.FromMilliseconds(uint.MaxValue - 1);

    /// <summary>Default per-request timeout covering every retry attempt of one REST call.</summary>
    public static readonly TimeSpan DefaultRequestTimeout = TimeSpan.FromSeconds(30);

    /// <summary>Default timeout for one <see cref="ICommunicationClient.ConnectAsync"/> attempt.</summary>
    public static readonly TimeSpan DefaultConnectTimeout = TimeSpan.FromSeconds(15);

    /// <summary>Default capacity, in batches, of each subscription's receive buffer.</summary>
    public const int DefaultSubscriptionBufferCapacity = 1024;

    /// <summary>Default total attempts for a safe REST call (first attempt plus two retries).</summary>
    public const int DefaultMaxRetryAttempts = 3;

    /// <summary>Upper bound of <see cref="MaxRetryAttempts"/>: safe REST calls make at most three total attempts.</summary>
    public const int MaxAllowedRetryAttempts = 3;

    /// <summary>
    /// Gateway root address, e.g. <c>http://127.0.0.1:5080/</c>. REST calls go to <c>{BaseAddress}api/v1/...</c> and the hub to
    /// <c>{BaseAddress}hubs/v1/communication</c>. A path is allowed (reverse proxy prefix); a missing trailing slash is added.
    /// </summary>
    public Uri? BaseAddress { get; set; }

    /// <summary>Optional caller identity sent as <c>X-Moav-Application-Id</c> on every REST request and on the hub connection.</summary>
    public string? ApplicationId { get; set; }

    /// <summary>Upper bound for one REST call including retries and backoff, and for one hub invocation.</summary>
    /// <remarks>Use a positive duration up to and including 4,294,967,294 milliseconds, or <see cref="Timeout.InfiniteTimeSpan"/>.</remarks>
    public TimeSpan RequestTimeout { get; set; } = DefaultRequestTimeout;

    /// <summary>Upper bound for one connection attempt (compatibility check plus hub handshake).</summary>
    /// <remarks>Use a positive duration up to and including 4,294,967,294 milliseconds, or <see cref="Timeout.InfiniteTimeSpan"/>.</remarks>
    public TimeSpan ConnectTimeout { get; set; } = DefaultConnectTimeout;

    /// <summary>
    /// Total attempts for safe REST calls (GET and the idempotent current-state query), 1 to <see cref="MaxAllowedRetryAttempts"/>
    /// (sdk.md). Retries happen only on transient failures: transport errors (including a response body that fails while it is
    /// read), timeouts, 408, 429, 502, 503 and 504. Every other status is permanent. Connection attempts do not use this setting:
    /// they follow the reconnect schedule within <see cref="ConnectTimeout"/>.
    /// </summary>
    public int MaxRetryAttempts { get; set; } = DefaultMaxRetryAttempts;

    /// <summary>Base delay of the jittered exponential REST backoff. A larger <c>Retry-After</c> from the gateway wins.</summary>
    public TimeSpan RetryBaseDelay { get; set; } = TimeSpan.FromMilliseconds(200);

    /// <summary>
    /// Clock for REST backoff, request and connect deadlines and initial connection retry delays. Tests can supply a manually
    /// controlled provider. SignalR's own automatic reconnect timing always uses the system clock.
    /// </summary>
    public TimeProvider TimeProvider { get; set; } = TimeProvider.System;

    /// <summary>Default per-subscription buffer capacity in batches (see <see cref="SubscriptionOverflowPolicy"/>).</summary>
    public int SubscriptionBufferCapacity { get; set; } = DefaultSubscriptionBufferCapacity;

    /// <summary>Default behaviour when a subscription's buffer is full because the consumer reads too slowly.</summary>
    public SubscriptionOverflowPolicy SubscriptionOverflowPolicy { get; set; } = SubscriptionOverflowPolicy.DropOldest;

    /// <summary>Throws <see cref="ArgumentException"/> when a setting is out of range.</summary>
    public void Validate()
    {
        if (BaseAddress is null || !BaseAddress.IsAbsoluteUri || (BaseAddress.Scheme != Uri.UriSchemeHttp && BaseAddress.Scheme != Uri.UriSchemeHttps))
        {
            throw new ArgumentException("BaseAddress must be an absolute http or https URI.", nameof(BaseAddress));
        }

        if (ApplicationId is not null && (string.IsNullOrWhiteSpace(ApplicationId) || ApplicationId.Any(char.IsControl)))
        {
            throw new ArgumentException("ApplicationId must be null or a non-blank header-safe value.", nameof(ApplicationId));
        }

        if (RequestTimeout != Timeout.InfiniteTimeSpan && (RequestTimeout <= TimeSpan.Zero || RequestTimeout > MaxTimerDelay))
        {
            throw new ArgumentException($"RequestTimeout must be positive and at most {MaxTimerDelay}, or infinite.", nameof(RequestTimeout));
        }

        if (ConnectTimeout != Timeout.InfiniteTimeSpan && (ConnectTimeout <= TimeSpan.Zero || ConnectTimeout > MaxTimerDelay))
        {
            throw new ArgumentException($"ConnectTimeout must be positive and at most {MaxTimerDelay}, or infinite.", nameof(ConnectTimeout));
        }

        if (MaxRetryAttempts is < 1 or > MaxAllowedRetryAttempts)
        {
            throw new ArgumentException($"MaxRetryAttempts must be between 1 and {MaxAllowedRetryAttempts}.", nameof(MaxRetryAttempts));
        }

        if (TimeProvider is null)
        {
            throw new ArgumentException("TimeProvider is required.", nameof(TimeProvider));
        }

        if (RetryBaseDelay < TimeSpan.Zero)
        {
            throw new ArgumentException("RetryBaseDelay must not be negative.", nameof(RetryBaseDelay));
        }

        if (SubscriptionBufferCapacity < 1)
        {
            throw new ArgumentException("SubscriptionBufferCapacity must be at least 1.", nameof(SubscriptionBufferCapacity));
        }

        if (!Enum.IsDefined(SubscriptionOverflowPolicy))
        {
            throw new ArgumentException("SubscriptionOverflowPolicy is not defined.", nameof(SubscriptionOverflowPolicy));
        }
    }

    /// <summary>A copy, so later changes to the caller's instance do not affect a constructed client.</summary>
    internal CommunicationClientOptions Clone() => new()
    {
        BaseAddress = BaseAddress,
        ApplicationId = ApplicationId,
        RequestTimeout = RequestTimeout,
        ConnectTimeout = ConnectTimeout,
        MaxRetryAttempts = MaxRetryAttempts,
        RetryBaseDelay = RetryBaseDelay,
        TimeProvider = TimeProvider,
        SubscriptionBufferCapacity = SubscriptionBufferCapacity,
        SubscriptionOverflowPolicy = SubscriptionOverflowPolicy,
    };
}

/// <summary>What a subscription does when its bounded receive buffer is full.</summary>
public enum SubscriptionOverflowPolicy
{
    /// <summary>
    /// Discard the oldest buffered batch to make room. The subscription stays live, <see cref="ISignalSubscription.DroppedBatches"/>
    /// counts the loss and consumers see a gap in <see cref="Contracts.Subscriptions.SignalBatch.BatchSequence"/>.
    /// </summary>
    DropOldest,

    /// <summary>
    /// Stop the subscription: it becomes <see cref="SubscriptionStatus.Faulted"/>, is released on the gateway, and readers get a
    /// <see cref="MoavSubscriptionException"/> with code <see cref="MoavSubscriptionException.BufferOverflowCode"/> after the
    /// batches buffered before the overflow.
    /// </summary>
    Fault,
}

/// <summary>Per-subscription settings for <see cref="ICommunicationClient.SubscribeSignalsAsync(IReadOnlyList{Contracts.Identity.StreamKey}, SignalSubscriptionOptions?, CancellationToken)"/>.</summary>
public sealed record SignalSubscriptionOptions
{
    public RecoveryOptions Recovery { get; init; } = new();
    /// <summary>Connection-scoped ID. Generated as <c>sub-{guid}</c> when null.</summary>
    public string? SubscriptionId { get; init; }

    /// <summary>Delivery mode. The gateway default for signals is <see cref="Contracts.Subscriptions.DeliveryMode.Latest"/>.</summary>
    public Contracts.Subscriptions.DeliveryMode Delivery { get; init; } = Contracts.Subscriptions.DeliveryMode.Latest;

    /// <summary>Coalescing interval for <see cref="Contracts.Subscriptions.DeliveryMode.Latest"/>; null uses the gateway default.</summary>
    public int? IntervalMs { get; init; }

    /// <summary>Quality policy.</summary>
    public Contracts.Subscriptions.QualityPolicy QualityPolicy { get; init; } = Contracts.Subscriptions.QualityPolicy.AllObservations;

    /// <summary>Receive the current state of every stream before live batches.</summary>
    public bool IncludeSnapshot { get; init; } = true;

    /// <summary>Buffer capacity in batches; null uses <see cref="CommunicationClientOptions.SubscriptionBufferCapacity"/>.</summary>
    public int? BufferCapacity { get; init; }

    /// <summary>Overflow policy; null uses <see cref="CommunicationClientOptions.SubscriptionOverflowPolicy"/>.</summary>
    public SubscriptionOverflowPolicy? OverflowPolicy { get; init; }
}
