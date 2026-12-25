using System.Collections.Concurrent;
using System.Collections.Frozen;
using System.Diagnostics;
using System.Globalization;
using System.Net.Http.Headers;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.SignalR;
using Microsoft.AspNetCore.SignalR.Client;
using Microsoft.AspNetCore.SignalR.Protocol;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moav.Client.Internal;
using Moav.Contracts.Catalog;
using Moav.Contracts.Errors;
using Moav.Contracts.Identity;
using Moav.Contracts.Observations;
using Moav.Contracts.Serialization;
using Moav.Contracts.Subscriptions;
using Moav.Contracts.System;

namespace Moav.Client;

/// <summary>
/// Default <see cref="ICommunicationClient"/>. Construct directly or register with
/// <see cref="MoavClientServiceCollectionExtensions.AddMoavClient(IServiceCollection, Action{CommunicationClientOptions})"/>. An injected <see cref="HttpClient"/> is used for REST and is
/// never disposed by the client; without one the client creates and disposes its own. The hub connection always uses its own
/// transport. There is no static mutable state.
/// </summary>
/// <remarks>
/// <para>Retries: safe REST calls (GET and the idempotent current-state query) make up to
/// <see cref="CommunicationClientOptions.MaxRetryAttempts"/> (at most three) attempts on transport errors, 408, 429, 502, 503 and
/// 504, with jittered exponential backoff, honouring <c>Retry-After</c>, all inside one
/// <see cref="CommunicationClientOptions.RequestTimeout"/> and the caller's token. Other 4xx and 5xx responses are never retried.</para>
/// <para>Connection: <see cref="ConnectAsync"/> verifies compatibility, then retries transient failures immediately and after 1, 2,
/// 5, 10 and 30 seconds (with jitter, or later when the gateway sends <c>Retry-After</c>) within
/// <see cref="CommunicationClientOptions.ConnectTimeout"/>; the connect loop is the only retry owner for these requests. A lost
/// connection is re-established on the same schedule, then every 30 seconds, until <see cref="DisconnectAsync"/> or disposal;
/// after each reconnect compatibility is verified again (retried on the same schedule) before the client reports
/// <see cref="ConnectionStatus.Connected"/> or accepts subscriptions, and an incompatible gateway stops reconnecting
/// (<see cref="ConnectionStatus.Incompatible"/>). Compatible reconnects restore each active selection independently.</para>
/// <para>Release: a subscription ID stays reserved until the gateway confirmed its release (or the connection it belonged to
/// closed), so a later subscription with the same ID is never removed by an earlier release.</para>
/// </remarks>
public sealed partial class CommunicationClient : ICommunicationClient, IDisposable
{
    private static readonly Regex HubErrorCode = HubErrorCodePattern();
    private static readonly FrozenSet<string> EventTargets =
        new[] { HubNames.SubscriptionAck, HubNames.Snapshot, HubNames.SnapshotComplete, HubNames.SignalBatch, HubNames.ReportBatch, HubNames.DeliveryGap,
            HubNames.RequestSubscriptionAck, HubNames.RequestChanged, HubNames.HealthChanged }.ToFrozenSet(StringComparer.Ordinal);

    private readonly CommunicationClientOptions options;
    private readonly TimeProvider time;
    internal TimeProvider Clock => time;
    private readonly HttpClient http;
    private readonly bool ownsHttp;
    private readonly ILogger logger;
    private readonly RestTransport rest;
    private readonly Uri hubUri;
    private readonly CancellationTokenSource lifetime = new();
    private readonly SemaphoreSlim lifecycle = new(1, 1);
    private readonly Lock gate = new();
    private readonly ConcurrentDictionary<string, SignalSubscription> entries = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, SignalSubscription> wireRoutes = new(StringComparer.Ordinal);
    private readonly CachedCatalog?[] catalogCache = new CachedCatalog?[2];
    private readonly ConditionalWeakTable<HubConnection, OrderedEventsProtocol> orderings = new();
    private readonly ConditionalWeakTable<HubConnection, MoavConnectionLimitException> refusals = new();

    // Guarded by gate.
    private HubConnection? hub;
    private ConnectAttempt? attempt;
    private SystemInfo? connectedInfo;
    private MoavCompatibilityException? incompatible;
    private TaskCompletionSource verification = Completed();
    private CancellationTokenSource? verifyLoop;
    private Task? disposal;
    private Task stopping = Task.CompletedTask;
    private long epoch;
    private CancellationTokenSource epochEnded = new();
    private string? transportId;
    private bool transportLost;

    private long unroutedEvents;
    private int disposed;

    /// <summary>Creates a client.</summary>
    /// <param name="options">Settings; copied, so later changes have no effect. <see cref="CommunicationClientOptions.BaseAddress"/> is required.</param>
    /// <param name="httpClient">Optional REST transport, e.g. from IHttpClientFactory. Not disposed by the client. Its BaseAddress is ignored.</param>
    /// <param name="logger">Optional logger.</param>
    public CommunicationClient(CommunicationClientOptions options, HttpClient? httpClient = null, ILogger<CommunicationClient>? logger = null)
    {
        ArgumentNullException.ThrowIfNull(options);
        options.Validate();
        this.options = options.Clone();
        time = this.options.TimeProvider;
        this.logger = logger is null ? NullLogger.Instance : new SafeLogger(logger);
        if (httpClient is null)
        {
            // Timeouts are owned by the client (RequestTimeout across retries), not by HttpClient.
            http = new HttpClient(new SocketsHttpHandler { PooledConnectionLifetime = TimeSpan.FromMinutes(2) }) { Timeout = Timeout.InfiniteTimeSpan };
            ownsHttp = true;
        }
        else
        {
            http = httpClient;
        }

        rest = new RestTransport(http, this.options, this.logger);
        hubUri = new Uri(RestTransport.EnsureTrailingSlash(this.options.BaseAddress!), HubNames.Route.TrimStart('/'));
    }

    /// <inheritdoc />
    public ConnectionStatus Status
    {
        get
        {
            if (Volatile.Read(ref disposed) == 1)
            {
                return ConnectionStatus.Disposed;
            }

            lock (gate)
            {
                if (attempt is not null)
                {
                    return ConnectionStatus.Connecting;
                }

                return hub?.State switch
                {
                    HubConnectionState.Connected => IsVerifiedLocked() ? ConnectionStatus.Connected : ConnectionStatus.Reconnecting,
                    HubConnectionState.Connecting => ConnectionStatus.Connecting,
                    HubConnectionState.Reconnecting => ConnectionStatus.Reconnecting,
                    _ => incompatible is null ? ConnectionStatus.Disconnected : ConnectionStatus.Incompatible,
                };
            }
        }
    }

    /// <inheritdoc />
    public SystemInfo? ConnectedSystemInfo
    {
        get
        {
            ThrowIfDisposed();
            lock (gate)
            {
                return connectedInfo;
            }
        }
    }

    /// <summary>
    /// Subscription IDs in use on this client: live or interrupted handles, and released handles whose release the gateway has
    /// not confirmed yet. Diagnostic.
    /// </summary>
    public int ActiveSubscriptionCount => entries.Count + watches.Count + healthHandles.Count;

    /// <summary>Test seam: awaited when SignalR reports Reconnecting, before the client processes the loss.</summary>
    internal Func<Task>? ConnectionLostHookForTests { get; set; }

    /// <summary>Test seam: awaited after a reconnect verification read <c>/system/info</c>, before its outcome is applied.</summary>
    internal Func<Task>? VerificationReadHookForTests { get; set; }

    internal ObservationValidator Observations { get; } = new();

    internal Action? BeforeInterruptForTests { get; set; }

    internal Func<SignalSubscription, Task>? SnapshotWaitForTests { get; set; }

    internal Action? VerificationFailureProcessedForTests { get; set; }

    internal Func<Task>? BeforeVerificationFailureForTests { get; set; }

    internal Func<string, Task>? BeforeSendForTests { get; set; }

    internal Action<AggregateException>? ConnectionFaultObservedForTests { get; set; }

    internal Action? SubscribeResultForTests { get; set; }

    internal Func<Task>? BeforeAckDispatchForTests { get; set; }

    /// <summary>Hub events that named no subscription of this client's current connection and were discarded. Diagnostic.</summary>
    public long UnroutedEvents => Interlocked.Read(ref unroutedEvents);

    /// <inheritdoc />
    public Task<SystemInfo> GetSystemInfoAsync(CancellationToken cancellationToken = default) =>
        RestAsync(token => rest.GetAsync<SystemInfo>("system/info", token), cancellationToken);

    /// <inheritdoc />
    public Task<CatalogManifest> GetCatalogAsync(bool includeSchemas = false, CancellationToken cancellationToken = default) =>
        RestAsync(
            async token =>
            {
                var slot = includeSchemas ? 1 : 0;
                var cached = Volatile.Read(ref catalogCache[slot]);
                var path = includeSchemas ? "catalog?view=full" : "catalog";
                var response = await rest.SendAsync<CatalogManifest>(HttpMethod.Get, path, null, cached?.ETag, token).ConfigureAwait(false);
                if (response.NotModified)
                {
                    return cached!.Manifest;
                }

                if (response.ETag is { } etag)
                {
                    Volatile.Write(ref catalogCache[slot], new CachedCatalog(etag, response.Value!));
                }

                Observations.Remember(response.Value!.Signals);
                return response.Value;
            },
            cancellationToken);

    /// <inheritdoc />
    public Task<Page<SignalDescriptor>> GetSignalsAsync(string? providerId = null, int? limit = null, string? cursor = null, CancellationToken cancellationToken = default) =>
        GetPageAsync<SignalDescriptor>("signals", providerId, limit, cursor, cancellationToken);

    /// <inheritdoc />
    public IAsyncEnumerable<SignalDescriptor> EnumerateSignalsAsync(string? providerId = null, int? pageSize = null, CancellationToken cancellationToken = default) =>
        EnumerateAsync<SignalDescriptor>("signals", providerId, pageSize, cancellationToken);

    /// <inheritdoc />
    public Task<SignalDescriptor> GetSignalAsync(string signalId, string? providerId = null, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(signalId);
        return RestAsync(async token =>
        {
            var descriptor = await rest.GetAsync<SignalDescriptor>(RestTransport.Query("signals/" + Uri.EscapeDataString(signalId), ("providerId", providerId)), token).ConfigureAwait(false);
            Observations.Remember([descriptor]);
            return descriptor;
        }, cancellationToken);
    }

    /// <inheritdoc />
    public Task<Page<EntityDescriptor>> GetEntitiesAsync(string? providerId = null, int? limit = null, string? cursor = null, CancellationToken cancellationToken = default) =>
        GetPageAsync<EntityDescriptor>("entities", providerId, limit, cursor, cancellationToken);

    /// <inheritdoc />
    public IAsyncEnumerable<EntityDescriptor> EnumerateEntitiesAsync(string? providerId = null, int? pageSize = null, CancellationToken cancellationToken = default) =>
        EnumerateAsync<EntityDescriptor>("entities", providerId, pageSize, cancellationToken);

    /// <inheritdoc />
    public Task<EntityDescriptor> GetEntityAsync(string providerId, string entityId, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(providerId);
        ArgumentException.ThrowIfNullOrEmpty(entityId);
        return RestAsync(token => rest.GetAsync<EntityDescriptor>(RestTransport.Query("entities/" + Uri.EscapeDataString(entityId), ("providerId", providerId)), token), cancellationToken);
    }

    /// <inheritdoc />
    public Task<Page<ReportDescriptor>> GetReportsAsync(string? providerId = null, int? limit = null, string? cursor = null, CancellationToken cancellationToken = default) =>
        GetPageAsync<ReportDescriptor>("reports", providerId, limit, cursor, cancellationToken);

    /// <inheritdoc />
    public Task<ReportDescriptor> GetReportAsync(string reportId, string? providerId = null, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(reportId);
        return RestAsync(token => rest.GetAsync<ReportDescriptor>(RestTransport.Query("reports/" + Uri.EscapeDataString(reportId), ("providerId", providerId)), token), cancellationToken);
    }

    /// <inheritdoc />
    public Task<CurrentSignalsResult> QueryCurrentSignalsAsync(IReadOnlyList<StreamKey> streams, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(streams);
        var query = new CurrentSignalsQuery(streams);
        return RestAsync(async token =>
        {
            var result = await rest.PostIdempotentAsync<CurrentSignalsQuery, CurrentSignalsResult>("current/signals/query", query, token).ConfigureAwait(false);
            if (string.IsNullOrWhiteSpace(result.GatewaySessionId) || result.Items.Count != query.Streams.Count)
            {
                throw new MoavConnectionException("Invalid current state session or stream count.");
            }

            // The gateway returns one state per request entry, including repeated keys.
            var remaining = query.Streams.CountBy(stream => stream).ToDictionary();
            foreach (var state in result.Items)
            {
                if (state is null)
                {
                    throw new MoavConnectionException("Null current state.");
                }

                var key = new StreamKey(state.ProviderId, state.EntityId, state.SignalId);
                if (!remaining.TryGetValue(key, out var count) || count == 0)
                {
                    throw new MoavConnectionException($"Unexpected current state for {key}.");
                }

                remaining[key] = count - 1;
                if (!ObservationValidator.BelongsTo(state.Latest, key, result.GatewaySessionId)
                    || !ObservationValidator.BelongsTo(state.LastValid, key, result.GatewaySessionId))
                {
                    throw new MoavConnectionException($"Invalid observation for signal '{state.SignalId}'.");
                }

                if (state.Latest is { } latest && !Observations.IsValid(latest) || state.LastValid is { } valid && !Observations.IsValid(valid))
                {
                    throw new MoavValidationException($"The value of signal '{state.SignalId}' does not represent its declared type.");
                }
            }

            return result;
        }, cancellationToken);
    }

    /// <inheritdoc />
    public async Task ConnectAsync(CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();
        cancellationToken.ThrowIfCancellationRequested();
        var waitStarted = time.GetUtcNow();
        while (true)
        {
            Task wait;
            bool joinedAttempt;
            ReconcileCurrent();
            lock (gate)
            {
                joinedAttempt = !(attempt is null && hub is { State: HubConnectionState.Connected or HubConnectionState.Reconnecting });
                if (joinedAttempt)
                {
                    wait = StartAttempt();
                }
                else
                {
                    // Connected only when the transport the client verified is the one SignalR has connected.
                    if (IsVerifiedLocked())
                    {
                        return;
                    }

                    // Wait for the current reconnect's outcome. The transport may have changed again since it was reconciled
                    // (the verification then still shows success): look again shortly.
                    var verified = verification.Task;
                    wait = verified.IsCompletedSuccessfully ? Task.Delay(TimeSpan.FromMilliseconds(50), time, cancellationToken) : verified;
                }
            }

            await WaitConnectedAsync(wait, joinedAttempt ? null : waitStarted, cancellationToken).ConfigureAwait(false);
            if (joinedAttempt)
            {
                return;
            }
        }
    }

    /// <summary>Starts or joins the connection attempt. Callers hold <see cref="gate"/>.</summary>
    private Task StartAttempt()
    {
        if (attempt is null)
        {
            // Publish the attempt and its cancellation together, so DisconnectAsync always sees and cancels it.
            incompatible = null;
            var created = new ConnectAttempt(CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token));
            created.Task = Task.Run(() => ConnectCoreAsync(created), CancellationToken.None);
            // All callers may cancel their waits before this shared attempt fails.
            _ = created.Task.ContinueWith(task =>
            {
                var failure = task.Exception!;
                ConnectionFaultObservedForTests?.Invoke(failure);
            }, CancellationToken.None,
                TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
            attempt = created;
        }

        // One shared attempt, bounded by ConnectTimeout; a waiting caller giving up does not cancel it for the others.
        return attempt.Task;
    }

    /// <summary>
    /// Waits for a connection attempt (bounded itself) or, when <paramref name="reconnectWaitStarted"/> is set, for a reconnect
    /// outcome within ConnectTimeout counted from then.
    /// </summary>
    private async Task WaitConnectedAsync(Task wait, DateTimeOffset? reconnectWaitStarted, CancellationToken cancellationToken)
    {
        try
        {
            if (reconnectWaitStarted is not { } since || options.ConnectTimeout == Timeout.InfiniteTimeSpan)
            {
                await wait.WaitAsync(cancellationToken).ConfigureAwait(false);
                return;
            }

            var remaining = options.ConnectTimeout - (time.GetUtcNow() - since);
            if (remaining <= TimeSpan.Zero)
            {
                throw new TimeoutException();
            }

            await wait.WaitAsync(remaining, time, cancellationToken).ConfigureAwait(false);
        }
        catch (TimeoutException ex)
        {
            throw new MoavConnectionException($"The connection to {hubUri} was not re-established and verified within {options.ConnectTimeout}.", ex);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested && lifetime.IsCancellationRequested)
        {
            throw DisposedError();
        }
    }

    /// <inheritdoc />
    /// <remarks>
    /// Cancels and awaits a connection attempt in progress, then stops the connection. Cancelling the token stops waiting;
    /// the stop itself continues and a later <see cref="ConnectAsync"/> waits for it.
    /// </remarks>
    public async Task DisconnectAsync(CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();
        cancellationToken.ThrowIfCancellationRequested();
        await CancelAttemptAsync(cancellationToken).ConfigureAwait(false);
        await lifecycle.WaitAsync(cancellationToken).ConfigureAwait(false);
        Task stop;
        try
        {
            stop = BeginTearDown(SubscriptionStatus.Closed, null);
        }
        finally
        {
            lifecycle.Release();
        }

        await stop.WaitAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public Task<ISignalSubscription> SubscribeSignalsAsync(IReadOnlyList<StreamKey> streams, SignalSubscriptionOptions? options = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(streams);
        options ??= new SignalSubscriptionOptions();
        var request = new SubscribeSignalsRequest(
            options.SubscriptionId ?? string.Empty,
            streams,
            options.Delivery,
            options.IntervalMs,
            options.QualityPolicy,
            options.IncludeSnapshot);
        return SubscribeCoreAsync(request, options.BufferCapacity, options.OverflowPolicy, cancellationToken, recovery: options.Recovery);
    }

    /// <inheritdoc />
    public Task<ISignalSubscription> SubscribeSignalsAsync(SubscribeSignalsRequest request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        return SubscribeCoreAsync(request, null, null, cancellationToken);
    }

    /// <inheritdoc />
    /// <remarks>
    /// Closes the handle and waits until the gateway confirmed the release (or the connection closed). Cancelling the token stops
    /// waiting, not the release: it continues in the background and the subscription ID stays reserved until it finishes.
    /// </remarks>
    public async Task UnsubscribeAsync(ISignalSubscription subscription, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(subscription);
        ThrowIfDisposed();
        cancellationToken.ThrowIfCancellationRequested();
        if (subscription is not SignalSubscription owned || !ReferenceEquals(owned.Owner, this))
        {
            throw new ArgumentException("The subscription belongs to another client.", nameof(subscription));
        }

        Close(owned, SubscriptionStatus.Closed, null);
        await StartRelease(owned).WaitAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Closes subscriptions and the connection, stops connection attempts and automatic reconnect, cancels in-flight calls and
    /// disposes the owned HttpClient. Idempotent.
    /// </summary>
    /// <remarks>Concurrent and repeated calls share one disposal and all complete only once it has finished.</remarks>
    public ValueTask DisposeAsync()
    {
        Task shared;
        lock (gate)
        {
            if (disposal is null)
            {
                Volatile.Write(ref disposed, 1);
                disposal = Task.Run(DisposeCoreAsync, CancellationToken.None);
            }

            shared = disposal;
        }

        return new ValueTask(shared);
    }

    private async Task DisposeCoreAsync()
    {
        await lifetime.CancelAsync().ConfigureAwait(false);
        await CancelAttemptAsync(CancellationToken.None).ConfigureAwait(false);
        await lifecycle.WaitAsync(CancellationToken.None).ConfigureAwait(false);
        Task stop;
        try
        {
            stop = BeginTearDown(SubscriptionStatus.Closed, null);
        }
        finally
        {
            lifecycle.Release();
        }

        await stop.ConfigureAwait(false);
        foreach (var subscription in entries.Values)
        {
            subscription.TakeRegistration();
            Close(subscription, SubscriptionStatus.Closed, null);
        }

        entries.Clear();
        wireRoutes.Clear();
        if (ownsHttp)
        {
            http.Dispose();
        }
    }

    /// <summary>Synchronous disposal for containers that dispose synchronously. Prefer <see cref="DisposeAsync"/>.</summary>
    public void Dispose() => DisposeAsync().AsTask().GetAwaiter().GetResult();

    /// <summary>Extracts the stable code from a hub error message such as <c>"... HubException: CODE: detail"</c>.</summary>
    internal static (string Code, string Detail) ParseHubError(string message)
    {
        var match = HubErrorCode.Match(message);
        return match.Success
            ? (match.Groups["code"].Value, match.Groups["detail"].Value)
            : (ErrorCodes.InternalError, message);
    }

    /// <summary>Handle disposal: close it and wait (bounded by RequestTimeout) for the gateway to confirm the release.</summary>
    internal async ValueTask DisposeSubscriptionAsync(SignalSubscription subscription)
    {
        Close(subscription, SubscriptionStatus.Closed, null);
        var release = StartRelease(subscription);
        try
        {
            await release.WaitAsync(options.RequestTimeout, time, CancellationToken.None).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            // The release continues in the background and keeps the ID reserved until it finishes.
            LogReleasePending(logger, subscription.SubscriptionId, subscription.WireId);
        }
    }

    /// <summary>Called when a <see cref="SubscriptionOverflowPolicy.Fault"/> buffer (or the pre-acknowledgement hold) is full.</summary>
    internal void OnSubscriptionOverflow(SignalSubscription subscription)
    {
        var error = new MoavSubscriptionException(
            subscription.SubscriptionId,
            MoavSubscriptionException.BufferOverflowCode,
            $"Subscription '{subscription.SubscriptionId}' was stopped: its buffer of {subscription.BufferCapacity} batches is full because the consumer reads too slowly.");
        // It may overflow while held before the acknowledgement, with the subscribe invocation still in flight.
        MarkIfPossiblyRegistered(subscription);
        if (Close(subscription, SubscriptionStatus.Faulted, error))
        {
            LogOverflow(logger, subscription.SubscriptionId, subscription.WireId, subscription.BufferCapacity);
            _ = StartRelease(subscription);
        }
    }

    /// <summary>Called when a <c>DeliveryGap</c> with <c>closed: true</c> was accepted: the gateway closed the subscription.</summary>
    internal void OnGatewayClosedSubscription(SignalSubscription subscription, DeliveryGap gap)
    {
        subscription.TakeRegistration();
        Close(
            subscription,
            SubscriptionStatus.Faulted,
            new MoavSubscriptionException(
                gap.SubscriptionId,
                MoavSubscriptionException.DeliveryGapCode,
                $"The gateway lost {gap.Lost} observations of subscription '{gap.SubscriptionId}' after batch {gap.AfterBatchSequence} ({gap.Reason}) and closed it. Subscribe again with a snapshot.",
                gap: gap));
        _ = StartRelease(subscription);
    }

    private void OnDeliveryGap(HubConnection connection, DeliveryGap gap)
    {
        if (watches.TryGetValue(gap.SubscriptionId, out var watch) && watch.Connection == connection)
        {
            watch.Close(new MoavSubscriptionException(gap.SubscriptionId, MoavSubscriptionException.DeliveryGapCode,
                "Request notifications lost. Refresh through REST.", gap: gap));
            return;
        }
        if (Route(connection, gap.SubscriptionId) is not { } subscription)
        {
            return;
        }

        gap = gap with { SubscriptionId = subscription.SubscriptionId };
        LogGap(logger, gap.SubscriptionId, subscription.WireId, gap.Lost, gap.Reason, gap.Closed);
        subscription.OnGap(gap);
    }

    private static TaskCompletionSource Completed()
    {
        var source = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        source.SetResult();
        return source;
    }

    private async Task<ISignalSubscription> SubscribeCoreAsync(SubscribeSignalsRequest request, int? capacity, SubscriptionOverflowPolicy? policy, CancellationToken cancellationToken, bool reports = false, RecoveryOptions? recovery = null, Action<object>? sink = null)
    {
        ThrowIfDisposed();
        cancellationToken.ThrowIfCancellationRequested();
        if (request.Streams is null)
        {
            throw new ArgumentException("Streams are required.", nameof(request));
        }

        if (recovery != null && (!Enum.IsDefined(recovery.Mode) || recovery.BufferCapacity < 1))
        {
            throw new ArgumentOutOfRangeException(nameof(recovery));
        }
        if (recovery?.Mode == RecoveryMode.HistoricalBackfill)
        {
            if (recovery.Duration is not { } duration || duration <= TimeSpan.Zero || duration > time.GetUtcNow() - DateTimeOffset.MinValue)
            {
                throw new ArgumentOutOfRangeException(nameof(recovery));
            }
            if (recovery.Checkpoint == null)
            {
                var baseline = await GetHistoryAvailabilityAsync(cancellationToken: cancellationToken).ConfigureAwait(false);
                recovery = recovery with { Checkpoint = baseline.CommittedPosition };
            }
        }
        var bufferCapacity = capacity ?? options.SubscriptionBufferCapacity;
        ArgumentOutOfRangeException.ThrowIfLessThan(bufferCapacity, 1, nameof(capacity));
        var overflowPolicy = policy ?? options.SubscriptionOverflowPolicy;
        if (!Enum.IsDefined(overflowPolicy))
        {
            throw new ArgumentOutOfRangeException(nameof(policy), overflowPolicy, "Undefined subscription overflow policy.");
        }

        if (string.IsNullOrWhiteSpace(request.SubscriptionId))
        {
            request = request with { SubscriptionId = "sub-" + Guid.NewGuid().ToString("N") };
        }

        var started = time.GetUtcNow();
        using var deadline = options.RequestTimeout == Timeout.InfiniteTimeSpan ? new CancellationTokenSource() : new CancellationTokenSource(options.RequestTimeout, time);
        using var bounded = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, lifetime.Token, deadline.Token);
        SignalSubscription subscription;
        HubConnection connection;
        while (true)
        {
            (connection, var connectionEpoch) = await AcquireConnectionAsync(bounded.Token, cancellationToken).ConfigureAwait(false);
            subscription = new SignalSubscription(this, connection, connectionEpoch, request, bufferCapacity, overflowPolicy) { Reports = reports, Recovery = recovery ?? new(), Sink = sink };
            subscription.BeginInvocation();
            await ReserveAsync(subscription, bounded.Token, cancellationToken).ConfigureAwait(false);

            // The reservation may have waited through a reconnect: invoke only on the same verified connection epoch, else
            // start over with the current one.
            if (wireRoutes.TryAdd(subscription.WireId, subscription) && IsCurrent(connection, connectionEpoch))
            {
                break;
            }

            subscription.EndInvocation();
            RemoveSubscription(subscription);
        }

        using var activity = StartSubscriptionActivity("Moav.Client.SubscribeSignals", subscription);
        using var scope = BeginSubscriptionScope(subscription);
        // Routed before invoking: the SubscriptionAck event drives the handle; the invocation result only confirms or rejects.
        // Releases wait for the whole operation, including snapshot initialization.
        SubscriptionAck result;
        try
        {
            try
            {
                result = await SendSelectionAsync(subscription, request, false, cancellationToken).ConfigureAwait(false)
                    ?? throw new MoavConnectionException("The gateway returned no subscription result.");
            }
            catch
            {
                // The gateway may have registered it anyway. Invocations of one connection run in order, so the release follows the
                // subscribe on the gateway; the ID stays reserved until then.
                Abandon(subscription);
                throw;
            }

            if (result.SubscriptionId != subscription.WireId)
            {
                OnProtocolViolation(subscription, "the invocation returned a different subscription ID");
                throw subscription.Failure!;
            }

            result = result with { SubscriptionId = subscription.SubscriptionId };
            SubscribeResultForTests?.Invoke();
            if (!result.Accepted)
            {
                try
                {
                    if (orderings.TryGetValue(connection, out var ordering))
                    {
                        await ordering.WhenDrainedAsync().WaitAsync(bounded.Token).ConfigureAwait(false);
                    }
                    else
                    {
                        Abandon(subscription);
                        throw new MoavConnectionException("Cannot verify the subscription rejection.");
                    }
                }
                catch (OperationCanceledException ex)
                {
                    Abandon(subscription);
                    cancellationToken.ThrowIfCancellationRequested();
                    ThrowIfDisposed();
                    throw new MoavConnectionException("Timed out verifying the subscription rejection.", ex);
                }
            }

            if (!result.Accepted && subscription.EventAck is not { Accepted: true })
            {
                // The gateway sends no SubscriptionAck event for a rejected subscription: nothing was registered.
                Discard(subscription);
                var code = result.Rejections.Count > 0 && result.Rejections.All(r => r.Code == result.Rejections[0].Code) ? result.Rejections[0].Code : ErrorCodes.ValidationFailed;
                var reasons = string.Join("; ", result.Rejections.Select(r => $"{r.Stream}: {r.Code} ({r.Detail})"));
                throw new MoavSubscriptionException(request.SubscriptionId, code, $"Subscription '{request.SubscriptionId}' was rejected: {reasons}.", result.Rejections);
            }

            // Accepted: wait (within the request deadline) for the SubscriptionAck event if it follows the result, then compare.
            string? violation;
            try
            {
                violation = await subscription.ConfirmAsync(result, RemainingRequestTime(started), time, cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                Abandon(subscription);
                throw;
            }

            if (violation is not null)
            {
                OnProtocolViolation(subscription, violation);
                throw subscription.Failure!;
            }

            if (subscription.IsTerminal || subscription.Status == SubscriptionStatus.Interrupted || subscription.Epoch != Interlocked.Read(ref epoch))
            {
                // Closed, faulted or interrupted while the invocation was in flight.
                var failure = subscription.Failure;
                Abandon(subscription);
                ThrowIfDisposed();
                throw failure as MoavException
                    ?? new MoavSubscriptionException(request.SubscriptionId, MoavSubscriptionException.ClosedCode, $"Subscription '{request.SubscriptionId}' was closed before it became live.");
            }

            if (request.IncludeSnapshot)
            {
                try
                {
                    if (SnapshotWaitForTests is { } wait)
                    {
                        await wait(subscription).ConfigureAwait(false);
                    }

                    await subscription.SnapshotReady.WaitAsync(bounded.Token).ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is OperationCanceledException or MoavException)
                {
                    Abandon(subscription);
                    cancellationToken.ThrowIfCancellationRequested();
                    ThrowIfDisposed();
                    throw ex as MoavException ?? new MoavConnectionException($"The snapshot of subscription '{request.SubscriptionId}' did not complete within {options.RequestTimeout}.", ex);
                }
            }

            if (subscription.Failure is MoavSubscriptionException { Gap: not null } closing)
            {
                throw closing;
            }

            LogSubscribed(logger, request.SubscriptionId, subscription.WireId, request.Streams.Count, result.Generation);
            return subscription;
        }
        catch (MoavException error) when (subscription.Failure is MoavSubscriptionException { Gap: not null } loss && !ReferenceEquals(error, loss))
        {
            // An invocation may fail independently after the gateway has already disclosed loss.
            throw loss;
        }
        finally
        {
            subscription.EndInvocation();
        }
    }

    /// <summary>
    /// Called when the gateway violated the subscription protocol (missing or contradictory acknowledgement, invalid snapshot):
    /// faults the handle with <see cref="MoavSubscriptionException.ProtocolErrorCode"/> and releases it on the gateway.
    /// </summary>
    internal void OnProtocolViolation(SignalSubscription subscription, string violation)
    {
        var error = new MoavSubscriptionException(subscription.SubscriptionId, MoavSubscriptionException.ProtocolErrorCode, $"Protocol error: {violation}. The subscription was released.");
        MarkIfPossiblyRegistered(subscription);

        if (Close(subscription, SubscriptionStatus.Faulted, error))
        {
            LogProtocolViolation(logger, subscription.SubscriptionId, subscription.WireId, violation);
        }

        _ = StartRelease(subscription);
    }

    /// <summary>Time left of the RequestTimeout budget that started at <paramref name="started"/>.</summary>
    private TimeSpan RemainingRequestTime(DateTimeOffset started)
    {
        if (options.RequestTimeout == Timeout.InfiniteTimeSpan)
        {
            return Timeout.InfiniteTimeSpan;
        }

        var left = options.RequestTimeout - (time.GetUtcNow() - started);
        return left > TimeSpan.Zero ? left : TimeSpan.Zero;
    }

    /// <summary>The connected, verified hub connection and its epoch; waits for a reconnect verification in progress.</summary>
    private async Task<(HubConnection Connection, long Epoch)> AcquireConnectionAsync(CancellationToken bounded, CancellationToken caller)
    {
        while (true)
        {
            Task verifying;
            ReconcileCurrent();
            lock (gate)
            {
                if (hub is null)
                {
                    if (incompatible is { } error)
                    {
                        throw new MoavCompatibilityException(error.ServerApiVersion, error.ClientApiVersion);
                    }

                    throw new InvalidOperationException("The client is not connected. Call ConnectAsync first.");
                }

                if (hub.State is not (HubConnectionState.Connected or HubConnectionState.Reconnecting))
                {
                    throw new MoavConnectionException($"The real-time connection is {hub.State}; subscribe again once it is connected.");
                }

                // While reconnecting or verifying, wait (within the request deadline) for a verified connection.
                if (IsVerifiedLocked())
                {
                    return (hub, epoch);
                }

                // The transport changed again since it was reconciled: look again shortly.
                verifying = verification.Task;
                if (verifying.IsCompletedSuccessfully)
                {
                    verifying = Task.Delay(TimeSpan.FromMilliseconds(50), time, bounded);
                }
            }

            try
            {
                // Faults with the verification outcome: incompatible, or the connection ended before it was verified.
                await verifying.WaitAsync(bounded).ConfigureAwait(false);
            }
            catch (OperationCanceledException ex) when (!caller.IsCancellationRequested && !lifetime.IsCancellationRequested)
            {
                throw new MoavConnectionException("The reconnected gateway was not verified in time; subscribe again once the client is connected.", ex);
            }
        }
    }

    /// <summary>Reserves the subscription ID, waiting for an earlier release of the same ID to finish.</summary>
    private async Task ReserveAsync(SignalSubscription subscription, CancellationToken bounded, CancellationToken caller)
    {
        var id = subscription.SubscriptionId;
        while (!entries.TryAdd(id, subscription))
        {
            if (!entries.TryGetValue(id, out var existing))
            {
                continue;
            }

            if (!existing.IsTerminal && !(existing.Status == SubscriptionStatus.Interrupted && !existing.InvocationSettled.IsCompleted))
            {
                throw new MoavSubscriptionException(id, ErrorCodes.DuplicateSubscription, $"Subscription '{id}' is already active on this client.");
            }

            try
            {
                if (!existing.InvocationSettled.IsCompleted)
                {
                    await existing.InvocationSettled.WaitAsync(bounded).ConfigureAwait(false);
                }
                else if (existing.Cleanup is { } release)
                {
                    await release.WaitAsync(bounded).ConfigureAwait(false);
                }
                else
                {
                    // Being removed right now.
                    await Task.Yield();
                    bounded.ThrowIfCancellationRequested();
                }
            }
            catch (OperationCanceledException) when (!caller.IsCancellationRequested && !lifetime.IsCancellationRequested)
            {
                throw new MoavSubscriptionException(id, ErrorCodes.DuplicateSubscription, $"Subscription '{id}' is still being released on the gateway.");
            }
        }
    }

    private async Task<T> InvokeAsync<T>(SignalSubscription subscription, string method, object argument, CancellationToken cancellationToken)
    {
        using var deadline = options.RequestTimeout == Timeout.InfiniteTimeSpan ? new CancellationTokenSource() : new CancellationTokenSource(options.RequestTimeout, time);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, lifetime.Token, deadline.Token);
        try
        {
            if (BeforeSendForTests is { } pause)
            {
                await pause(method).ConfigureAwait(false);
            }

            var bound = new TransportArgument(subscription.Connection, subscription.TransportId, argument);
            return await subscription.Connection.InvokeAsync<T>(method, bound, timeout.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (OperationCanceledException) when (lifetime.IsCancellationRequested)
        {
            throw DisposedError();
        }
        catch (OperationCanceledException ex) when (deadline.IsCancellationRequested)
        {
            throw new MoavConnectionException($"{method} timed out after {options.RequestTimeout}.", ex);
        }
        catch (HubException ex)
        {
            var (code, detail) = ParseHubError(ex.Message);
            if (code == ErrorCodes.InternalError &&
                (subscription.Connection.State != HubConnectionState.Connected || ex.Message.StartsWith("The server closed the connection", StringComparison.Ordinal)))
            {
                // Pending invocations fail with a code-less HubException when the server closes the connection.
                throw new MoavConnectionException($"{method} failed because the connection closed: {ex.Message}", ex);
            }

            throw new MoavSubscriptionException(subscription.SubscriptionId, code, detail, null, ex);
        }
        catch (Exception ex) when (ex is not MoavException and not ObjectDisposedException)
        {
            throw new MoavConnectionException($"{method} failed: {ex.Message}", ex);
        }
    }

    /// <summary>
    /// Starts (once) the gateway release of a closed subscription. It retries until the gateway confirms the release, the
    /// connection epoch it belonged to ends (the gateway released it with the connection) or the client is disposed; the ID stays
    /// reserved until then. Never faults.
    /// </summary>
    private Task StartRelease(SignalSubscription subscription)
    {
        if (subscription.Cleanup is { } existing)
        {
            return existing;
        }

        var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var winner = subscription.SetCleanup(completion.Task);
        if (!ReferenceEquals(winner, completion.Task))
        {
            return winner;
        }

        _ = Task.Run(() => ReleaseUntilConfirmedAsync(subscription, completion), CancellationToken.None);
        return completion.Task;
    }

    private async Task ReleaseUntilConfirmedAsync(SignalSubscription subscription, TaskCompletionSource completion)
    {
        try
        {
            // Decide only once the subscribe invocation's outcome (and the epoch it may be registered in) is settled.
            await subscription.InvocationSettled.ConfigureAwait(false);
            if (!subscription.TakeRegistration())
            {
                return;
            }

            using var activity = StartSubscriptionActivity("Moav.Client.Unsubscribe", subscription);
            using var scope = BeginSubscriptionScope(subscription);
            for (var retry = 1; !lifetime.IsCancellationRequested; retry++)
            {
                var connection = subscription.Connection;
                var ended = EpochEndedToken();
                if (connection.State != HubConnectionState.Connected || Interlocked.Read(ref epoch) != subscription.Epoch)
                {
                    // The connection it was registered on is gone; the gateway released it with that connection.
                    return;
                }

                try
                {
                    // True or false: either way the gateway no longer holds it. Events it sent before the result may still be
                    // queued for dispatch: free the ID only after them, so they never reach a later subscription with this ID.
                    await InvokeAsync<bool>(subscription, HubNames.Unsubscribe, subscription.WireId, CancellationToken.None).ConfigureAwait(false);
                    await DrainEventsAsync(subscription, ended).ConfigureAwait(false);
                    return;
                }
                catch (Exception ex) when (ex is MoavException or ObjectDisposedException)
                {
                    // A failed invocation does not prove the release: keep the ID reserved and retry on the reconnect schedule
                    // (then every 30 s) until confirmed, or until the connection ends.
                    LogReleaseFailed(logger, subscription.SubscriptionId, subscription.WireId, retry, ex);
                }

                // Wake early when the epoch ends: the gateway then released it with that connection.
                using var wake = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token, ended);
                try
                {
                    await Task.Delay(ReconnectPolicy.NextDelay(retry), time, wake.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (!lifetime.IsCancellationRequested)
                {
                    // Checked at the top of the loop.
                }
            }
        }
        catch (OperationCanceledException)
        {
            // Disposal or the end of this epoch releases the registration with the connection.
        }
        finally
        {
            RemoveSubscription(subscription);
            completion.TrySetResult();
        }
    }

    private async Task ConnectCoreAsync(ConnectAttempt current)
    {
        var abort = current.Abort;
        Exception? last = null;
        try
        {
            await lifecycle.WaitAsync(abort.Token).ConfigureAwait(false);
            try
            {
                Task previousStop;
                HubConnection? stale;
                lock (gate)
                {
                    if (hub is { State: not HubConnectionState.Disconnected })
                    {
                        return;
                    }

                    previousStop = stopping;
                    stale = hub;
                    hub = null;
                }

                await previousStop.WaitAsync(abort.Token).ConfigureAwait(false);
                if (stale is not null)
                {
                    await stale.DisposeAsync().ConfigureAwait(false);
                }

                using var deadline = options.ConnectTimeout == Timeout.InfiniteTimeSpan ? new CancellationTokenSource() : new CancellationTokenSource(options.ConnectTimeout, time);
                using var linked = CancellationTokenSource.CreateLinkedTokenSource(abort.Token, deadline.Token);
                var token = linked.Token;
                var started = time.GetUtcNow();
                for (var retry = 0; ; retry++)
                {
                    try
                    {
                        await ConnectOnceAsync(current, token).ConfigureAwait(false);
                        return;
                    }
                    catch (Exception ex) when (!token.IsCancellationRequested && IsTransientConnectFailure(ex))
                    {
                        last = ex;
                    }

                    var delay = RetryDelay(retry, last);
                    if (options.ConnectTimeout != Timeout.InfiniteTimeSpan && time.GetUtcNow() - started + delay >= options.ConnectTimeout)
                    {
                        throw new MoavConnectionException($"Connecting to {hubUri} failed after {retry + 1} attempts within {options.ConnectTimeout}: {last.Message}", last);
                    }

                    LogConnectRetry(logger, retry + 1, delay.TotalMilliseconds, last.Message);
                    await ReconnectPolicy.DelayAsync(delay, time, token).ConfigureAwait(false);
                }
            }
            finally
            {
                lifecycle.Release();
            }
        }
        catch (OperationCanceledException ex)
        {
            if (lifetime.IsCancellationRequested)
            {
                throw DisposedError();
            }

            throw new MoavConnectionException(
                current.CancelledByDisconnect
                    ? "The connection attempt was cancelled by DisconnectAsync."
                    : $"Connecting to {hubUri} timed out after {options.ConnectTimeout}{(last is null ? string.Empty : ": " + last.Message)}.",
                last ?? ex);
        }
        catch (Exception ex) when (ex is not MoavException and not ObjectDisposedException)
        {
            throw new MoavConnectionException($"Connecting to {hubUri} failed: {ex.Message}", ex);
        }
        finally
        {
            lock (gate)
            {
                if (ReferenceEquals(attempt, current))
                {
                    attempt = null;
                }
            }

            abort.Dispose();
        }
    }

    /// <summary>One attempt: compatibility first, then the hub handshake. Never leaves a started connection unpublished.</summary>
    private async Task ConnectOnceAsync(ConnectAttempt current, CancellationToken token)
    {
        // Single attempt: the connect loop owns the retries.
        var info = await rest.GetOnceAsync<SystemInfo>("system/info", token).ConfigureAwait(false);
        if (!ApiVersions.IsCompatible(info.ApiVersion))
        {
            var error = new MoavCompatibilityException(info.ApiVersion, ApiVersions.Current);
            lock (gate)
            {
                incompatible = error;
            }

            throw error;
        }

        var connection = BuildHubConnection();
        var published = false;
        try
        {
            try
            {
                await connection.StartAsync(token).ConfigureAwait(false);
            }
            catch (Exception ex) when (!token.IsCancellationRequested && MoavConnectionLimitException.From(ex) is not null)
            {
                throw MoavConnectionLimitException.From(ex)!;
            }

            lock (gate)
            {
                if (refusals.TryGetValue(connection, out var refused))
                {
                    throw refused;
                }

                // A disconnect or disposal that cancelled this attempt wins, even if the handshake just completed.
                if (!current.Abort.IsCancellationRequested)
                {
                    hub = connection;
                    connectedInfo = info;
                    incompatible = null;
                    verification = Completed();
                    transportId = connection.ConnectionId;
                    transportLost = false;
                    AdvanceEpoch();
                    published = true;
                }
            }

            // Events raised before the connection was published were ignored: catch up with a loss that happened meanwhile.
            Reconcile(connection, null);

            current.Abort.Token.ThrowIfCancellationRequested();
            LogConnected(logger, hubUri, info.GatewaySessionId);
        }
        finally
        {
            if (!published)
            {
                await connection.DisposeAsync().ConfigureAwait(false);
            }
        }
    }

    /// <summary>Transient: network errors and timeouts, 408, 429, 502, 503 and 504. Incompatibility and other statuses are permanent.</summary>
    private static bool IsTransientConnectFailure(Exception error) => error switch
    {
        MoavCompatibilityException or MoavConnectionLimitException or ObjectDisposedException => false,
        MoavApiException api => RestTransport.IsTransient(api.Status),
        HttpRequestException { StatusCode: { } status } => RestTransport.IsTransient(status),
        _ => true,
    };

    /// <summary>The reconnect schedule delay for <paramref name="retry"/>, or the gateway's longer <c>Retry-After</c>.</summary>
    private static TimeSpan RetryDelay(int retry, Exception? failure)
    {
        var delay = ReconnectPolicy.NextDelay(retry);
        return failure is MoavApiException { RetryAfter: { } server } && server > delay ? server : delay;
    }

    private async Task CancelAttemptAsync(CancellationToken cancellationToken)
    {
        ConnectAttempt? pending;
        lock (gate)
        {
            pending = attempt;
        }

        if (pending is null)
        {
            return;
        }

        pending.CancelledByDisconnect = true;
        try
        {
            await pending.Abort.CancelAsync().ConfigureAwait(false);
        }
        catch (ObjectDisposedException)
        {
            // The attempt finished meanwhile.
        }

        try
        {
            await pending.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested && ex is MoavException or ObjectDisposedException or OperationCanceledException)
        {
            // The cancelled attempt's own outcome belongs to its ConnectAsync callers.
        }
    }

    private HubConnection BuildHubConnection()
    {
        var json = new JsonHubProtocolOptions();
        MoavJson.Configure(json.PayloadSerializerOptions);
        var ordering = new OrderedEventsProtocol(new JsonHubProtocol(Options.Create(json)), EventTargets);
        HubConnection? built = null;
        var builder = new HubConnectionBuilder()
            .WithUrl(hubUri, connectionOptions =>
            {
                if (options.ApplicationId is { } applicationId)
                {
                    connectionOptions.Headers[RestTransport.ApplicationIdHeader] = applicationId;
                }
            })
            .WithAutomaticReconnect(new ReconnectPolicy(limit => OnReconnectLimited(built, limit)));
        builder.Services.AddSingleton<IHubProtocol>(ordering);
        var connection = builder.Build();
        built = connection;
        orderings.AddOrUpdate(connection, ordering);
        ordering.BindingFailed = (target, id) =>
        {
            if (Route(connection, id) is not { } handle)
            {
                throw new InvalidDataException($"Cannot route malformed {target} event.");
            }

            OnProtocolViolation(handle, $"could not bind {target}");
        };

        // Handlers are synchronous and never block the receive loop. Each counts its dispatch (see OrderedEventsProtocol).
        connection.On<SubscriptionAck>(HubNames.SubscriptionAck, async ack =>
        {
            if (BeforeAckDispatchForTests is { } hook)
            {
                await hook().ConfigureAwait(false);
            }

            Dispatch(ordering, () =>
            {
                // A health registration is driven by its invocation result.
                if (!healthRoutes.ContainsKey(ack.SubscriptionId) && Route(connection, ack.SubscriptionId) is { } handle)
                {
                    handle.Accept(ack with { SubscriptionId = handle.SubscriptionId });
                }
            });
        });
        connection.On<JsonElement>(HubNames.Snapshot, chunk => Dispatch(ordering, () =>
            {
                if (Route(connection, chunk.GetProperty("subscriptionId").GetString()) is { } handle)
                {
                    if (handle.Reports)
                    {
                        handle.OnReports(chunk.Deserialize<ReportSnapshotChunk>(MoavJson.Options)! with { SubscriptionId = handle.SubscriptionId });
                    }
                    else
                    {
                        handle.OnSnapshot(chunk.Deserialize<SnapshotChunk>(MoavJson.Options)! with { SubscriptionId = handle.SubscriptionId });
                    }
                }
            }));
        connection.On<SnapshotComplete>(HubNames.SnapshotComplete, complete => Dispatch(ordering, () =>
            {
                if (Route(connection, complete.SubscriptionId) is { } handle)
                {
                    handle.OnSnapshotComplete(complete with { SubscriptionId = handle.SubscriptionId });
                }
            }));
        connection.On<ReportBatch>(HubNames.ReportBatch, batch => Dispatch(ordering, () =>
        {
            if (Route(connection, batch.SubscriptionId) is { Reports: true } handle)
            {
                handle.OnReports(batch with { SubscriptionId = handle.SubscriptionId });
            }
        }));
        connection.On<SignalBatch>(HubNames.SignalBatch, batch => Dispatch(ordering, () =>
            {
                if (Route(connection, batch.SubscriptionId) is { Reports: false } handle)
                {
                    handle.OnBatch(batch with { SubscriptionId = handle.SubscriptionId });
                }
            }));
        connection.On<Contracts.Requests.RequestSubscriptionAck>(HubNames.RequestSubscriptionAck, ack => Dispatch(ordering, () =>
        {
            if (watches.TryGetValue(ack.SubscriptionId, out var watch) && watch.Connection == connection)
            {
                watch.Accept(ack);
            }
        }));
        connection.On<Contracts.Requests.RequestChanged>(HubNames.RequestChanged, change => Dispatch(ordering, () =>
        {
            if (watches.TryGetValue(change.SubscriptionId, out var watch) && watch.Connection == connection)
            {
                watch.Changed(change);
            }
        }));
        connection.On<DeliveryGap>(HubNames.DeliveryGap, gap => Dispatch(ordering, () => OnDeliveryGap(connection, gap)));
        connection.On<JsonElement>(HubNames.HealthChanged, change => Dispatch(ordering, () => OnHealthChanged(connection, change)));
        connection.Reconnecting += async error =>
        {
            if (ConnectionLostHookForTests is { } hook)
            {
                await hook().ConfigureAwait(false);
            }

            LogReconnecting(logger, error?.Message);
            Reconcile(connection, error);
        };
        connection.Reconnected += newConnectionId =>
        {
            Reconcile(connection, null);
            return Task.CompletedTask;
        };
        connection.Closed += error =>
        {
            if (MoavConnectionLimitException.From(error) is { } limit)
            {
                // Remembered in case the connection is not published yet (see ConnectOnceAsync).
                refusals.AddOrUpdate(connection, limit);
            }

            ordering.Reset();
            OnConnectionClosed(connection, error);
            return Task.CompletedTask;
        };
        return connection;
    }

    /// <summary>
    /// A reconnect attempt was refused for the connection limit. Reconnecting continues with backoff; whoever waits for
    /// this reconnect gets the typed failure now, and later callers wait for the next outcome.
    /// </summary>
    private void OnReconnectLimited(HubConnection? connection, MoavConnectionLimitException limit)
    {
        lock (gate)
        {
            if (connection is null || !ReferenceEquals(hub, connection) || !transportLost || verification.Task.IsCompleted)
            {
                return;
            }

            var refused = verification;
            verification = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            Fail(refused, limit);
        }
    }

    private static void Dispatch(OrderedEventsProtocol ordering, Action handle)
    {
        try
        {
            handle();
        }
        finally
        {
            ordering.MarkDispatched();
        }
    }

    /// <summary>
    /// Keep the ID reserved until all earlier events have been dispatched or this connection epoch ends.
    /// </summary>
    private async Task DrainEventsAsync(SignalSubscription subscription, CancellationToken ended)
    {
        if (!orderings.TryGetValue(subscription.Connection, out var ordering))
        {
            return;
        }

        using var stop = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token, ended);
        var drain = ordering.WhenDrainedAsync();
        try
        {
            await drain.WaitAsync(options.RequestTimeout, time, stop.Token).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            LogDrainTimeout(logger, subscription.SubscriptionId, subscription.WireId);
            await drain.WaitAsync(stop.Token).ConfigureAwait(false);
        }
    }

    private void RemoveSubscription(SignalSubscription subscription)
    {
        wireRoutes.TryRemove(new KeyValuePair<string, SignalSubscription>(subscription.WireId, subscription));
        entries.TryRemove(new KeyValuePair<string, SignalSubscription>(subscription.SubscriptionId, subscription));
    }

    private SignalSubscription? Route(HubConnection connection, string? wireId)
    {
        if (wireId is not null && wireRoutes.TryGetValue(wireId, out var subscription)
            && ReferenceEquals(subscription.Connection, connection))
        {
            return subscription;
        }

        Interlocked.Increment(ref unroutedEvents);
        return null;
    }

    /// <summary>
    /// Brings the client's view of <paramref name="connection"/> in line with SignalR's. SignalR raises Reconnecting, Reconnected
    /// and Closed without awaiting them, so their handlers can run late or in any order. Instead of trusting the order, every
    /// handler, and every caller that needs a verified connection, compares SignalR's state and connection ID with the transport
    /// the client last processed: a lost transport is processed once (new epoch, interrupted handles, a fresh unverified
    /// completion source), and a new connected transport starts exactly one verification.
    /// </summary>
    private void Reconcile(HubConnection connection, Exception? cause)
    {
        CancellationTokenSource? superseded = null;
        CancellationTokenSource? loop = null;
        TaskCompletionSource? pending = null;
        string? verifying = null;
        long? lostEpoch = null;
        lock (gate)
        {
            if (!ReferenceEquals(hub, connection))
            {
                return;
            }

            var (state, id) = Observe(connection);
            if (!transportLost && (state != HubConnectionState.Connected || id != transportId))
            {
                lostEpoch = epoch;
                if (orderings.TryGetValue(connection, out var ordering))
                {
                    ordering.Reset();
                }

                transportLost = true;
                AdvanceEpoch();
                superseded = verifyLoop;
                verifyLoop = null;

                // Unverified until the reconnected gateway proves compatible. A fresh completion source per loss, so a
                // superseded verification can never complete the current one; waiters on a superseded one get the current outcome.
                var fresh = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                if (!verification.Task.IsCompleted)
                {
                    Forward(fresh.Task, verification);
                }

                verification = fresh;
            }

            if (transportLost && state == HubConnectionState.Connected && id is not null && !verification.Task.IsCompleted
                && !lifetime.IsCancellationRequested)
            {
                transportId = id;
                transportLost = false;
                verifying = id;
                loop = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
                verifyLoop = loop;
                pending = verification;
            }
        }

        Cancel(superseded);
        if (loop is not null)
        {
            _ = Task.Run(() => VerifyAfterReconnectAsync(connection, verifying!, pending!, loop), CancellationToken.None);
        }

        if (lostEpoch is { } ended)
        {
            BeforeInterruptForTests?.Invoke();

            // Only handles of the lost transport: a later transport may already be verified and carry new subscriptions.
            foreach (var subscription in Of(connection).Where(subscription => subscription.Epoch <= ended))
            {
                subscription.Interrupt(new MoavConnectionException($"The real-time connection was lost; subscription '{subscription.SubscriptionId}' was released by the gateway.", cause), ended);
            }
        }
    }

    /// <summary>Reconciles the client's current connection, if any (see <see cref="Reconcile"/>).</summary>
    private void ReconcileCurrent()
    {
        HubConnection? current;
        lock (gate)
        {
            current = hub;
        }

        if (current is not null)
        {
            Reconcile(current, null);
        }
    }

    /// <summary>SignalR's state and transport ID, read consistently: an ID that changed while reading counts as not connected.</summary>
    private static (HubConnectionState State, string? Id) Observe(HubConnection connection)
    {
        var id = connection.ConnectionId;
        var state = connection.State;
        return state == HubConnectionState.Connected && id is not null && id == connection.ConnectionId
            ? (state, id)
            : (state == HubConnectionState.Connected ? HubConnectionState.Reconnecting : state, null);
    }

    /// <summary>
    /// True when SignalR has the transport the client verified connected and nothing superseded that verification. Callers hold
    /// <see cref="gate"/>.
    /// </summary>
    private bool IsVerifiedLocked() =>
        hub is not null
        && !transportLost
        && verification.Task.IsCompletedSuccessfully
        && Observe(hub) is (HubConnectionState.Connected, var id)
        && id == transportId;

    /// <summary>
    /// Verifies compatibility of a reconnected gateway, retrying transient failures on the reconnect schedule until it succeeds,
    /// the connection is lost again, closed or stopped. Only a compatible answer completes the verification successfully;
    /// incompatibility or a permanent failure stops the connection and faults the verification and the handles.
    /// </summary>
    private async Task VerifyAfterReconnectAsync(HubConnection connection, string transport, TaskCompletionSource pending, CancellationTokenSource loop)
    {
        try
        {
            for (var retry = 0; ; retry++)
            {
                Exception failure;
                try
                {
                    var info = await rest.GetOnceAsync<SystemInfo>("system/info", loop.Token).ConfigureAwait(false);
                    if (!ApiVersions.IsCompatible(info.ApiVersion))
                    {
                        LogIncompatible(logger, info.ApiVersion);
                        await FailVerificationAsync(connection, transport, pending, loop, new MoavCompatibilityException(info.ApiVersion, ApiVersions.Current)).ConfigureAwait(false);
                        return;
                    }

                    if (VerificationReadHookForTests is { } hook)
                    {
                        await hook().ConfigureAwait(false);
                    }

                    var catalog = await rest.GetOnceAsync<CatalogManifest>("catalog", loop.Token).ConfigureAwait(false);
                    if (string.IsNullOrWhiteSpace(info.GatewaySessionId) || info.CatalogRevision != catalog.Revision)
                    {
                        throw new MoavConnectionException("Gateway session or catalog changed during verification.");
                    }

                    List<SignalSubscription> interrupted;
                    long verifiedEpoch;
                    CancellationToken ended;
                    lock (gate)
                    {
                        if (!OwnsVerification(connection, transport, pending, loop))
                        {
                            return;
                        }

                        verifiedEpoch = epoch;
                        ended = epochEnded.Token;
                        interrupted = Of(connection).Where(item => item.Epoch < epoch).ToList();
                        foreach (var item in interrupted)
                        {
                            item.Interrupt(new MoavConnectionException("Connection interrupted."));
                        }

                        Observations.Remember(catalog.Signals);
                        connectedInfo = info;
                        pending.TrySetResult();
                    }

                    foreach (var item in interrupted)
                    {
                        _ = RestoreAsync(item, catalog, verifiedEpoch, transport, ended);
                    }

                    LogReconnected(logger);
                    return;
                }
                catch (Exception ex) when (!loop.IsCancellationRequested
                    && ex is MoavException or HttpRequestException && IsTransientConnectFailure(ex))
                {
                    failure = ex;
                }

                var delay = RetryDelay(retry, failure);
                LogVerifyRetry(logger, retry + 1, delay.TotalMilliseconds, failure);
                await ReconnectPolicy.DelayAsync(delay, time, loop.Token).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (loop.IsCancellationRequested)
        {
            // Superseded by another loss, closed, disconnected or disposed; whoever cancelled decides the outcome.
        }
        catch (Exception ex)
        {
            // Permanent failures and unexpected errors must both resolve the pending verification.
            await FailVerificationAsync(
                connection,
                transport,
                pending,
                loop,
                new MoavConnectionException($"The reconnected gateway could not be verified: {ex.Message}", ex)).ConfigureAwait(false);
        }
        finally
        {
            lock (gate)
            {
                if (ReferenceEquals(verifyLoop, loop))
                {
                    verifyLoop = null;
                }
            }

            loop.Dispose();
        }
    }

    /// <summary>Starts a new connection epoch and wakes everything waiting on the old one. Callers hold <see cref="gate"/>.</summary>
    private void AdvanceEpoch()
    {
        epoch++;
        var ended = epochEnded;
        epochEnded = new CancellationTokenSource();

        // Callbacks run asynchronously, never inline under the gate.
        _ = ended.CancelAsync();
    }

    /// <summary>A token cancelled when the current connection epoch ends.</summary>
    private CancellationToken EpochEndedToken()
    {
        lock (gate)
        {
            return epochEnded.Token;
        }
    }

    /// <summary>Stops <paramref name="connection"/> (no more reconnects), faults its handles and the pending verification.</summary>
    private async Task FailVerificationAsync(HubConnection connection, string transport, TaskCompletionSource pending, CancellationTokenSource loop, Exception error)
    {
        try
        {
            await lifecycle.WaitAsync(loop.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return;
        }

        try
        {
            if (BeforeVerificationFailureForTests is { } pause)
            {
                await pause().ConfigureAwait(false);
            }

            _ = BeginTearDown(SubscriptionStatus.Faulted, error, () => OwnsVerification(connection, transport, pending, loop));
            VerificationFailureProcessedForTests?.Invoke();
        }
        finally
        {
            lifecycle.Release();
        }
    }

    // Called under gate, immediately before publishing success or detaching the failed connection.
    private bool OwnsVerification(HubConnection connection, string transport, TaskCompletionSource pending, CancellationTokenSource loop) =>
        ReferenceEquals(verifyLoop, loop) && ReferenceEquals(hub, connection) && ReferenceEquals(verification, pending)
        && !transportLost && transportId == transport && Observe(connection) == (HubConnectionState.Connected, transport);

    /// <summary>Completes <paramref name="superseded"/> with the outcome of <paramref name="current"/>.</summary>
    private static void Forward(Task current, TaskCompletionSource superseded) =>
        current.ContinueWith(
            static (outcome, state) =>
            {
                var target = (TaskCompletionSource)state!;
                if (outcome.Exception is { } error)
                {
                    Fail(target, error.InnerException ?? error);
                }
                else
                {
                    target.TrySetResult();
                }
            },
            superseded,
            CancellationToken.None,
            TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);

    private static void Cancel(CancellationTokenSource? source)
    {
        try
        {
            source?.Cancel();
        }
        catch (ObjectDisposedException)
        {
            // Its loop already ended.
        }
    }

    /// <summary>Faults <paramref name="source"/> and observes the fault, so an unawaited verification never reports it as unobserved.</summary>
    private static void Fail(TaskCompletionSource source, Exception error)
    {
        if (source.TrySetException(error))
        {
            _ = source.Task.Exception;
        }
    }

    private void OnConnectionClosed(HubConnection connection, Exception? cause)
    {
        _ = CloseWatchesAsync(connection, cause);
        _ = CloseHealthAsync(connection, (Exception?)MoavConnectionLimitException.From(cause) ??
            new MoavConnectionException("The real-time connection closed; the health subscription ended.", cause));
        CancellationTokenSource? superseded = null;
        lock (gate)
        {
            if (ReferenceEquals(hub, connection))
            {
                // Processed as lost here, so a late Reconnecting handler does not replace the failed verification.
                transportLost = true;
                AdvanceEpoch();
                superseded = verifyLoop;
                verifyLoop = null;
                Fail(verification, (Exception?)MoavConnectionLimitException.From(cause) ??
                    new MoavConnectionException("The real-time connection closed before the gateway was verified.", cause));
            }
        }

        Cancel(superseded);
        foreach (var subscription in Of(connection))
        {
            subscription.TakeRegistration();
            if (!subscription.IsTerminal)
            {
                Close(subscription, SubscriptionStatus.Faulted, (Exception?)MoavConnectionLimitException.From(cause) ??
                    new MoavConnectionException($"The real-time connection closed; subscription '{subscription.SubscriptionId}' ended.", cause));
                RemoveSubscription(subscription);
            }
        }
    }

    /// <summary>
    /// Checks <paramref name="stillCurrent"/> under the gate, detaches the current connection, ends its subscriptions and starts stopping it.
    /// Callers hold <see cref="lifecycle"/>. Returns the pending stop, which never faults.
    /// </summary>
    private Task BeginTearDown(SubscriptionStatus status, Exception? error, Func<bool>? stillCurrent = null)
    {
        HubConnection? connection;
        CancellationTokenSource? superseded;
        lock (gate)
        {
            connection = hub;
            if (connection is null || stillCurrent?.Invoke() == false)
            {
                return stopping;
            }

            hub = null;
            connectedInfo = null;
            AdvanceEpoch();
            if (error is MoavCompatibilityException compatibility)
            {
                incompatible = compatibility;
            }

            superseded = verifyLoop;
            verifyLoop = null;
            Fail(verification, error ?? new MoavConnectionException("The connection was closed by DisconnectAsync or disposal."));
        }

        Cancel(superseded);

        // Stopping the connection releases every subscription on the gateway.
        foreach (var subscription in Of(connection))
        {
            subscription.TakeRegistration();
            Close(subscription, status, error);
            RemoveSubscription(subscription);
        }

        lock (gate)
        {
            stopping = Task.WhenAll(CloseWatchesAsync(connection, error), CloseHealthAsync(connection, error), StopAsync(stopping, connection));
            return stopping;
        }
    }

    private async Task StopAsync(Task previous, HubConnection connection)
    {
        await previous.ConfigureAwait(false);
        try
        {
            await connection.StopAsync(CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            LogStopFailed(logger, ex);
        }
        finally
        {
            await connection.DisposeAsync().ConfigureAwait(false);
        }
    }

    private List<SignalSubscription> Of(HubConnection connection) =>
        [.. entries.Values.Where(subscription => ReferenceEquals(subscription.Connection, connection))];

    private static bool Close(SignalSubscription subscription, SubscriptionStatus status, Exception? error) => subscription.Terminate(status, error);

    /// <summary>Nothing was registered on the gateway: close and free the ID now.</summary>
    private void Discard(SignalSubscription subscription)
    {
        subscription.TakeRegistration();
        Close(subscription, SubscriptionStatus.Closed, null);
        RemoveSubscription(subscription);
    }

    /// <summary>The outcome on the gateway is unknown: close, release in the background and keep the ID reserved until then.</summary>
    private void Abandon(SignalSubscription subscription)
    {
        if (subscription.Failure is not MoavSubscriptionException { Gap: not null })
        {
            MarkIfPossiblyRegistered(subscription);
        }

        Close(subscription, SubscriptionStatus.Closed, null);
        _ = StartRelease(subscription);
    }

    /// <summary>True when <paramref name="connection"/> is still the client's connection, in <paramref name="connectionEpoch"/>, connected and verified.</summary>
    private bool IsCurrent(HubConnection connection, long connectionEpoch)
    {
        lock (gate)
        {
            return ReferenceEquals(hub, connection) && epoch == connectionEpoch && IsVerifiedLocked();
        }
    }

    /// <summary>
    /// Marks that the gateway may hold the subscription (its invocation may still be in flight) while its connection epoch is
    /// current; the release then unsubscribes, which the gateway processes after the subscribe on the same connection.
    /// </summary>
    private void MarkIfPossiblyRegistered(SignalSubscription subscription)
    {
        if (subscription.Status != SubscriptionStatus.Interrupted && subscription.Epoch == Interlocked.Read(ref epoch))
        {
            subscription.MarkPossiblyRegistered();
        }
    }

    private async Task<T> RestAsync<T>(Func<CancellationToken, Task<T>> call, CancellationToken cancellationToken)
    {
        ThrowIfDisposed();
        cancellationToken.ThrowIfCancellationRequested();
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, lifetime.Token);
        try
        {
            return await call(linked.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested && lifetime.IsCancellationRequested)
        {
            throw DisposedError();
        }
    }

    private Task<Page<T>> GetPageAsync<T>(string path, string? providerId, int? limit, string? cursor, CancellationToken cancellationToken) =>
        RestAsync(
            async token =>
            {
                var page = await rest.GetAsync<Page<T>>(
                    RestTransport.Query(path, ("providerId", providerId), ("limit", limit?.ToString(CultureInfo.InvariantCulture)), ("cursor", cursor)),
                    token).ConfigureAwait(false);
                if (page.HasMore ? string.IsNullOrWhiteSpace(page.NextCursor) || page.NextCursor == cursor : page.NextCursor is not null)
                {
                    throw new MoavConnectionException("Invalid discovery page cursor.");
                }

                if (page.Items is IEnumerable<SignalDescriptor> signals)
                {
                    Observations.Remember(signals);
                }

                return page;
            },
            cancellationToken);

    private async IAsyncEnumerable<T> EnumerateAsync<T>(string path, string? providerId, int? pageSize, [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        ThrowIfDisposed();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        string? cursor = null;
        do
        {
            var page = await GetPageAsync<T>(path, providerId, pageSize, cursor, cancellationToken).ConfigureAwait(false);
            cursor = page.NextCursor;
            if (cursor is not null && !seen.Add(cursor))
            {
                throw new MoavConnectionException("Repeated discovery page cursor.");
            }

            foreach (var item in page.Items)
            {
                // Checked per item, not only per page.
                cancellationToken.ThrowIfCancellationRequested();
                ThrowIfDisposed();
                yield return item;
            }
        }
        while (cursor is not null);
    }

    private void ThrowIfDisposed() => ObjectDisposedException.ThrowIf(Volatile.Read(ref disposed) == 1, this);

    private static ObjectDisposedException DisposedError() => new(nameof(CommunicationClient));

    [GeneratedRegex(@"(?<code>[A-Z][A-Z0-9]*(?:_[A-Z0-9]+)+): (?<detail>.*)\z", RegexOptions.Singleline | RegexOptions.CultureInvariant)]
    private static partial Regex HubErrorCodePattern();

    [LoggerMessage(Level = LogLevel.Warning, Message = "StatusChanged handler failed for subscription {SubscriptionId} (wire {WireSubscriptionId})")]
    internal partial void LogStatusHandlerFailure(string subscriptionId, string wireSubscriptionId, Exception exception);

    [LoggerMessage(Level = LogLevel.Information, Message = "Connected to {HubUri} (gateway session {GatewaySessionId})")]
    private static partial void LogConnected(ILogger logger, Uri hubUri, string gatewaySessionId);

    [LoggerMessage(Level = LogLevel.Information, Message = "Connection attempt {Attempt} failed; retrying in {DelayMs} ms: {Reason}")]
    private static partial void LogConnectRetry(ILogger logger, int attempt, double delayMs, string reason);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Real-time connection lost, reconnecting: {Reason}. Subscriptions are interrupted.")]
    private static partial void LogReconnecting(ILogger logger, string? reason);

    [LoggerMessage(Level = LogLevel.Information, Message = "Real-time connection re-established and verified; interrupted subscriptions must be renewed")]
    private static partial void LogReconnected(ILogger logger);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Compatibility check {Attempt} after reconnect failed; retrying in {DelayMs} ms")]
    private static partial void LogVerifyRetry(ILogger logger, int attempt, double delayMs, Exception exception);

    [LoggerMessage(Level = LogLevel.Error, Message = "The gateway came back with incompatible API version {ApiVersion}; reconnecting stopped")]
    private static partial void LogIncompatible(ILogger logger, string? apiVersion);

    [LoggerMessage(Level = LogLevel.Debug, Message = "Subscribed {SubscriptionId} (wire {WireSubscriptionId}) to {StreamCount} streams (generation {Generation})")]
    private static partial void LogSubscribed(ILogger logger, string subscriptionId, string wireSubscriptionId, int streamCount, long generation);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Subscription {SubscriptionId} (wire {WireSubscriptionId}) faulted: buffer of {Capacity} batches overflowed")]
    private static partial void LogOverflow(ILogger logger, string subscriptionId, string wireSubscriptionId, int capacity);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Delivery gap on {SubscriptionId} (wire {WireSubscriptionId}): {Lost} observations lost ({Reason}), closed={Closed}")]
    private static partial void LogGap(ILogger logger, string subscriptionId, string wireSubscriptionId, long lost, string reason, bool closed);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Releasing subscription {SubscriptionId} (wire {WireSubscriptionId}) on the gateway failed (attempt {Attempt}); retrying")]
    private static partial void LogReleaseFailed(ILogger logger, string subscriptionId, string wireSubscriptionId, int attempt, Exception exception);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Subscription {SubscriptionId} (wire {WireSubscriptionId}) faulted on a protocol error and was released: {Violation}")]
    private static partial void LogProtocolViolation(ILogger logger, string subscriptionId, string wireSubscriptionId, string violation);

    [LoggerMessage(Level = LogLevel.Debug, Message = "Release of subscription {SubscriptionId} (wire {WireSubscriptionId}) is still pending; it continues in the background")]
    private static partial void LogReleasePending(ILogger logger, string subscriptionId, string wireSubscriptionId);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Events for {SubscriptionId} (wire {WireSubscriptionId}) received before an invocation result were not dispatched within the request timeout")]
    private static partial void LogDrainTimeout(ILogger logger, string subscriptionId, string wireSubscriptionId);

    [LoggerMessage(Level = LogLevel.Debug, Message = "Stopping the hub connection failed")]
    private static partial void LogStopFailed(ILogger logger, Exception exception);

    private sealed record CachedCatalog(EntityTagHeaderValue ETag, CatalogManifest Manifest);

    private static readonly ActivitySource Activities = new("Moav.Client");

    private static Activity? StartSubscriptionActivity(string name, SignalSubscription subscription) =>
        Activities.StartActivity(name, ActivityKind.Client)?
            .SetTag("moav.subscription.id", subscription.SubscriptionId)
            .SetTag("moav.subscription.wire_id", subscription.WireId);

    private static readonly Func<ILogger, string, string, IDisposable?> SubscriptionScope =
        LoggerMessage.DefineScope<string, string>("Subscription {SubscriptionId} (wire {WireSubscriptionId})");

    private IDisposable? BeginSubscriptionScope(SignalSubscription subscription) =>
        SubscriptionScope(logger, subscription.SubscriptionId, subscription.WireId);

    // Diagnostics must never interrupt delivery, cleanup or reconnect verification.
    private sealed class SafeLogger(ILogger sink) : ILogger
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull
        {
            try
            {
                return sink.BeginScope(state) is { } scope ? new SafeScope(scope) : null;
            }
            catch (Exception)
            {
                return null;
            }
        }

        private sealed class SafeScope(IDisposable scope) : IDisposable
        {
            public void Dispose()
            {
                try
                {
                    scope.Dispose();
                }
                catch (Exception)
                {
                    // A failed sink cannot report its own failure.
                }
            }
        }

        public bool IsEnabled(LogLevel logLevel)
        {
            try
            {
                return sink.IsEnabled(logLevel);
            }
            catch (Exception)
            {
                return false;
            }
        }

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            try
            {
                sink.Log(logLevel, eventId, state, exception, formatter);
            }
            catch (Exception)
            {
                // A failed sink cannot report its own failure.
            }
        }
    }

    private sealed class ConnectAttempt(CancellationTokenSource abort)
    {
        private int cancelledByDisconnect;

        public CancellationTokenSource Abort { get; } = abort;

        public Task Task { get; set; } = Task.CompletedTask;

        public bool CancelledByDisconnect
        {
            get => Volatile.Read(ref cancelledByDisconnect) == 1;
            set => Volatile.Write(ref cancelledByDisconnect, value ? 1 : 0);
        }
    }
}
