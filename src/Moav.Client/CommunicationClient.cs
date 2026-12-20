using System.Collections.Concurrent;
using System.Globalization;
using System.Net.Http.Headers;
using System.Runtime.CompilerServices;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.SignalR;
using Microsoft.AspNetCore.SignalR.Client;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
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
/// <see cref="MoavClientServiceCollectionExtensions.AddMoavClient"/>. An injected <see cref="HttpClient"/> is used for REST and is
/// never disposed by the client; without one the client creates and disposes its own. The hub connection always uses its own
/// transport. There is no static mutable state.
/// </summary>
/// <remarks>
/// <para>Retries: safe REST calls (GET and the idempotent current-state query) make up to
/// <see cref="CommunicationClientOptions.MaxRetryAttempts"/> attempts on transport errors, 408, 429 and 5xx other than 501,
/// with jittered exponential backoff, honouring <c>Retry-After</c>, all inside one
/// <see cref="CommunicationClientOptions.RequestTimeout"/> and the caller's token. 4xx responses are never retried.</para>
/// <para>Reconnect: a lost real-time connection is re-established automatically after 0, 1, 2, 5, 10 and then every 30 seconds
/// (with jitter) until <see cref="DisconnectAsync"/> or disposal. Subscriptions are not restored in this version: they become
/// <see cref="SubscriptionStatus.Interrupted"/> when the connection drops, and callers subscribe again once
/// <see cref="Status"/> is <see cref="ConnectionStatus.Connected"/>.</para>
/// </remarks>
public sealed partial class CommunicationClient : ICommunicationClient, IDisposable
{
    private static readonly Regex HubErrorCode = HubErrorCodePattern();

    private readonly CommunicationClientOptions options;
    private readonly HttpClient http;
    private readonly bool ownsHttp;
    private readonly ILogger logger;
    private readonly RestTransport rest;
    private readonly Uri hubUri;
    private readonly CancellationTokenSource lifetime = new();
    private readonly SemaphoreSlim lifecycle = new(1, 1);
    private readonly Lock gate = new();
    private readonly ConcurrentDictionary<string, SignalSubscription> subscriptions = new(StringComparer.Ordinal);
    private readonly CachedCatalog?[] catalogCache = new CachedCatalog?[2];
    private HubConnection? hub;
    private Task? connecting;
    private ConnectAttempt? attempt;
    private SystemInfo? connectedInfo;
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
        this.logger = (ILogger?)logger ?? NullLogger.Instance;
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
                if (connecting is not null)
                {
                    return ConnectionStatus.Connecting;
                }

                return hub?.State switch
                {
                    HubConnectionState.Connected => ConnectionStatus.Connected,
                    HubConnectionState.Connecting => ConnectionStatus.Connecting,
                    HubConnectionState.Reconnecting => ConnectionStatus.Reconnecting,
                    _ => ConnectionStatus.Disconnected,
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

    /// <summary>Subscription handles that are pending or live on this client. Diagnostic.</summary>
    public int ActiveSubscriptionCount => subscriptions.Count;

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

                return response.Value!;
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
        return RestAsync(token => rest.GetAsync<SignalDescriptor>(RestTransport.Query("signals/" + Uri.EscapeDataString(signalId), ("providerId", providerId)), token), cancellationToken);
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
        return RestAsync(token => rest.PostIdempotentAsync<CurrentSignalsQuery, CurrentSignalsResult>("current/signals/query", query, token), cancellationToken);
    }

    /// <inheritdoc />
    public async Task ConnectAsync(CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();
        cancellationToken.ThrowIfCancellationRequested();
        Task shared;
        lock (gate)
        {
            if (connecting is null && hub is { State: HubConnectionState.Connected or HubConnectionState.Reconnecting })
            {
                return;
            }

            // One shared attempt, bounded by ConnectTimeout; one waiting caller giving up does not cancel it for the others.
            shared = connecting ??= Task.Run(ConnectCoreAsync, CancellationToken.None);
        }

        await shared.WaitAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async Task DisconnectAsync(CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();
        cancellationToken.ThrowIfCancellationRequested();
        CancelPendingConnect();
        await lifecycle.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await TearDownAsync().ConfigureAwait(false);
        }
        finally
        {
            lifecycle.Release();
        }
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
        return SubscribeCoreAsync(request, options.BufferCapacity, options.OverflowPolicy, cancellationToken);
    }

    /// <inheritdoc />
    public Task<ISignalSubscription> SubscribeSignalsAsync(SubscribeSignalsRequest request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        return SubscribeCoreAsync(request, null, null, cancellationToken);
    }

    /// <inheritdoc />
    public async Task UnsubscribeAsync(ISignalSubscription subscription, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(subscription);
        ThrowIfDisposed();
        cancellationToken.ThrowIfCancellationRequested();
        if (subscription is not SignalSubscription owned || !ReferenceEquals(owned.Owner, this))
        {
            throw new ArgumentException("The subscription belongs to another client.", nameof(subscription));
        }

        await ReleaseAsync(owned, throwOnError: true, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Closes subscriptions and the connection, stops automatic reconnect, cancels in-flight calls and disposes the owned
    /// HttpClient. Idempotent.
    /// </summary>
    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref disposed, 1) == 1)
        {
            return;
        }

        CancelPendingConnect();
        await lifetime.CancelAsync().ConfigureAwait(false);
        await lifecycle.WaitAsync(CancellationToken.None).ConfigureAwait(false);
        try
        {
            await TearDownAsync().ConfigureAwait(false);
        }
        finally
        {
            lifecycle.Release();
        }

        foreach (var subscription in subscriptions.Values)
        {
            Close(subscription, SubscriptionStatus.Closed, null);
        }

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

    /// <summary>Releases a subscription: closes the handle and, if the gateway may still hold it, unsubscribes once.</summary>
    internal async ValueTask ReleaseAsync(SignalSubscription subscription, bool throwOnError, CancellationToken cancellationToken)
    {
        Close(subscription, SubscriptionStatus.Closed, null);
        if (!subscription.TakeRegistration())
        {
            return;
        }

        var connection = subscription.Connection;
        if (connection.State != HubConnectionState.Connected)
        {
            // The gateway releases every subscription of a closed connection.
            return;
        }

        try
        {
            await InvokeAsync<bool>(connection, HubNames.Unsubscribe, subscription.SubscriptionId, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (!throwOnError && ex is MoavException or OperationCanceledException or ObjectDisposedException)
        {
            LogReleaseFailed(logger, subscription.SubscriptionId, ex);
        }
    }

    /// <summary>Called on the receive loop when a <see cref="SubscriptionOverflowPolicy.Fault"/> buffer is full.</summary>
    internal void OnSubscriptionOverflow(SignalSubscription subscription)
    {
        var error = new MoavSubscriptionException(
            subscription.SubscriptionId,
            MoavSubscriptionException.BufferOverflowCode,
            $"Subscription '{subscription.SubscriptionId}' was stopped: its buffer of {subscription.BufferCapacity} batches is full because the consumer reads too slowly.");
        if (Close(subscription, SubscriptionStatus.Faulted, error))
        {
            LogOverflow(logger, subscription.SubscriptionId, subscription.BufferCapacity);

            // Release on the gateway without blocking the receive loop.
            _ = Task.Run(() => ReleaseAsync(subscription, throwOnError: false, CancellationToken.None).AsTask(), CancellationToken.None);
        }
    }

    private async Task<ISignalSubscription> SubscribeCoreAsync(SubscribeSignalsRequest request, int? capacity, SubscriptionOverflowPolicy? policy, CancellationToken cancellationToken)
    {
        ThrowIfDisposed();
        cancellationToken.ThrowIfCancellationRequested();
        if (request.Streams is null)
        {
            throw new ArgumentException("Streams are required.", nameof(request));
        }

        var bufferCapacity = capacity ?? options.SubscriptionBufferCapacity;
        ArgumentOutOfRangeException.ThrowIfLessThan(bufferCapacity, 1, nameof(capacity));
        if (string.IsNullOrWhiteSpace(request.SubscriptionId))
        {
            request = request with { SubscriptionId = "sub-" + Guid.NewGuid().ToString("N") };
        }

        HubConnection connection;
        lock (gate)
        {
            connection = hub is { State: HubConnectionState.Connected } current
                ? current
                : throw new InvalidOperationException("The client is not connected. Call ConnectAsync first.");
        }

        var subscription = new SignalSubscription(this, connection, request, bufferCapacity, policy ?? options.SubscriptionOverflowPolicy);

        // Route before invoking: SubscriptionAck, Snapshot and SnapshotComplete events precede the invocation result.
        if (!subscriptions.TryAdd(request.SubscriptionId, subscription))
        {
            throw new MoavSubscriptionException(request.SubscriptionId, ErrorCodes.DuplicateSubscription, $"Subscription '{request.SubscriptionId}' is already active on this client.");
        }

        SubscriptionAck ack;
        try
        {
            ack = await InvokeAsync<SubscriptionAck>(connection, HubNames.SubscribeSignals, request, cancellationToken).ConfigureAwait(false);
        }
        catch (MoavSubscriptionException)
        {
            Discard(subscription);
            throw;
        }
        catch (Exception ex) when (ex is MoavConnectionException or OperationCanceledException or ObjectDisposedException)
        {
            // The gateway may have registered it anyway. Invocations of one connection run in order on the gateway, so this
            // unsubscribe follows the subscribe and releases it.
            Discard(subscription);
            ReleaseAbandoned(connection, request.SubscriptionId);
            throw;
        }

        if (!ack.Accepted)
        {
            Discard(subscription);
            var code = ack.Rejections.Count > 0 && ack.Rejections.All(r => r.Code == ack.Rejections[0].Code) ? ack.Rejections[0].Code : ErrorCodes.ValidationFailed;
            var reasons = string.Join("; ", ack.Rejections.Select(r => $"{r.Stream}: {r.Code} ({r.Detail})"));
            throw new MoavSubscriptionException(request.SubscriptionId, code, $"Subscription '{request.SubscriptionId}' was rejected: {reasons}.", ack.Rejections);
        }

        subscription.Accept(ack);
        if (subscription.IsTerminal)
        {
            // Closed while the acknowledgement was in flight (connection lost, delivery gap, overflow, disposal). Releasing an
            // already released ID is harmless.
            subscriptions.TryRemove(new KeyValuePair<string, SignalSubscription>(request.SubscriptionId, subscription));
            ReleaseAbandoned(connection, request.SubscriptionId);
            ThrowIfDisposed();
            throw subscription.Failure as MoavException ?? new MoavSubscriptionException(request.SubscriptionId, MoavSubscriptionException.ClosedCode, $"Subscription '{request.SubscriptionId}' was closed before it became live.");
        }

        if (request.IncludeSnapshot)
        {
            try
            {
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, lifetime.Token);
                if (options.RequestTimeout != Timeout.InfiniteTimeSpan)
                {
                    timeout.CancelAfter(options.RequestTimeout);
                }

                await subscription.SnapshotReady.WaitAsync(timeout.Token).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is OperationCanceledException or MoavException)
            {
                await ReleaseAsync(subscription, throwOnError: false, CancellationToken.None).ConfigureAwait(false);
                cancellationToken.ThrowIfCancellationRequested();
                ThrowIfDisposed();
                throw ex as MoavException ?? new MoavConnectionException($"The snapshot of subscription '{request.SubscriptionId}' did not complete within {options.RequestTimeout}.", ex);
            }
        }

        LogSubscribed(logger, request.SubscriptionId, request.Streams.Count, ack.Generation);
        return subscription;
    }

    private async Task<T> InvokeAsync<T>(HubConnection connection, string method, object argument, CancellationToken cancellationToken)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, lifetime.Token);
        if (options.RequestTimeout != Timeout.InfiniteTimeSpan)
        {
            timeout.CancelAfter(options.RequestTimeout);
        }

        try
        {
            return await connection.InvokeAsync<T>(method, argument, timeout.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (OperationCanceledException) when (lifetime.IsCancellationRequested)
        {
            throw DisposedError();
        }
        catch (OperationCanceledException ex) when (timeout.IsCancellationRequested)
        {
            throw new MoavConnectionException($"{method} timed out after {options.RequestTimeout}.", ex);
        }
        catch (HubException ex)
        {
            var (code, detail) = ParseHubError(ex.Message);
            if (code == ErrorCodes.InternalError &&
                (connection.State != HubConnectionState.Connected || ex.Message.StartsWith("The server closed the connection", StringComparison.Ordinal)))
            {
                // Pending invocations fail with a code-less HubException when the server closes the connection.
                throw new MoavConnectionException($"{method} failed because the connection closed: {ex.Message}", ex);
            }

            var subscriptionId = argument as string ?? (argument as SubscribeSignalsRequest)?.SubscriptionId ?? string.Empty;
            throw new MoavSubscriptionException(subscriptionId, code, detail, null, ex);
        }
        catch (Exception ex) when (ex is not MoavException and not ObjectDisposedException)
        {
            throw new MoavConnectionException($"{method} failed: {ex.Message}", ex);
        }
    }

    private void ReleaseAbandoned(HubConnection connection, string subscriptionId)
    {
        if (connection.State != HubConnectionState.Connected)
        {
            return;
        }

        _ = Task.Run(
            async () =>
            {
                try
                {
                    await connection.InvokeAsync<bool>(HubNames.Unsubscribe, subscriptionId, CancellationToken.None)
                        .WaitAsync(options.RequestTimeout, CancellationToken.None)
                        .ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is not OutOfMemoryException)
                {
                    LogReleaseFailed(logger, subscriptionId, ex);
                }
            },
            CancellationToken.None);
    }

    private async Task ConnectCoreAsync()
    {
        var current = new ConnectAttempt(CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token));
        lock (gate)
        {
            attempt = current;
        }

        var abort = current.Abort;
        try
        {
            await lifecycle.WaitAsync(abort.Token).ConfigureAwait(false);
            try
            {
                HubConnection? stale;
                lock (gate)
                {
                    if (hub is { State: not HubConnectionState.Disconnected })
                    {
                        return;
                    }

                    stale = hub;
                    hub = null;
                }

                if (stale is not null)
                {
                    await stale.DisposeAsync().ConfigureAwait(false);
                }

                if (options.ConnectTimeout != Timeout.InfiniteTimeSpan)
                {
                    abort.CancelAfter(options.ConnectTimeout);
                }

                // Compatibility first: never open the hub against an incompatible gateway.
                var info = await rest.GetAsync<SystemInfo>("system/info", abort.Token).ConfigureAwait(false);
                if (!ApiVersions.IsCompatible(info.ApiVersion))
                {
                    throw new MoavCompatibilityException(info.ApiVersion, ApiVersions.Current);
                }

                var connection = BuildHubConnection();
                try
                {
                    await connection.StartAsync(abort.Token).ConfigureAwait(false);
                }
                catch
                {
                    await connection.DisposeAsync().ConfigureAwait(false);
                    throw;
                }

                lock (gate)
                {
                    hub = connection;
                    connectedInfo = info;
                }

                LogConnected(logger, hubUri, info.GatewaySessionId);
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
                current.CancelledByDisconnect ? "The connection attempt was cancelled by DisconnectAsync." : $"Connecting to {hubUri} timed out after {options.ConnectTimeout}.",
                ex);
        }
        catch (Exception ex) when (ex is not MoavException and not ObjectDisposedException)
        {
            throw new MoavConnectionException($"Connecting to {hubUri} failed: {ex.Message}", ex);
        }
        finally
        {
            lock (gate)
            {
                connecting = null;
                attempt = null;
            }

            abort.Dispose();
        }
    }

    private HubConnection BuildHubConnection()
    {
        var connection = new HubConnectionBuilder()
            .WithUrl(hubUri, connectionOptions =>
            {
                if (options.ApplicationId is { } applicationId)
                {
                    connectionOptions.Headers[RestTransport.ApplicationIdHeader] = applicationId;
                }
            })
            .AddJsonProtocol(protocol => MoavJson.Configure(protocol.PayloadSerializerOptions))
            .WithAutomaticReconnect(new ReconnectPolicy())
            .Build();

        // Handlers are synchronous and never block the receive loop.
        connection.On<SubscriptionAck>(HubNames.SubscriptionAck, ack => Route(connection, ack.SubscriptionId)?.Accept(ack));
        connection.On<SnapshotChunk>(HubNames.Snapshot, chunk => Route(connection, chunk.SubscriptionId)?.OnSnapshot(chunk));
        connection.On<SnapshotComplete>(HubNames.SnapshotComplete, complete => Route(connection, complete.SubscriptionId)?.OnSnapshotComplete(complete));
        connection.On<SignalBatch>(HubNames.SignalBatch, batch => Route(connection, batch.SubscriptionId)?.OnBatch(batch));
        connection.On<DeliveryGap>(HubNames.DeliveryGap, gap => OnDeliveryGap(connection, gap));
        connection.Reconnecting += error =>
        {
            LogReconnecting(logger, error?.Message);
            Interrupt(connection, error);
            return Task.CompletedTask;
        };
        connection.Reconnected += _ =>
        {
            LogReconnected(logger);
            return Task.CompletedTask;
        };
        connection.Closed += error =>
        {
            Interrupt(connection, error);
            return Task.CompletedTask;
        };
        return connection;
    }

    /// <summary>Handles a <c>DeliveryGap</c> event of <paramref name="connection"/>. Internal for tests.</summary>
    internal void OnDeliveryGap(HubConnection connection, DeliveryGap gap)
    {
        if (Route(connection, gap.SubscriptionId) is not { } subscription)
        {
            return;
        }

        LogGap(logger, gap.SubscriptionId, gap.Lost, gap.Reason, gap.Closed);
        if (subscription.OnGap(gap))
        {
            // The gateway closed the subscription: nothing left to unsubscribe.
            subscription.TakeRegistration();
            Close(
                subscription,
                SubscriptionStatus.Faulted,
                new MoavSubscriptionException(
                    gap.SubscriptionId,
                    MoavSubscriptionException.DeliveryGapCode,
                    $"The gateway lost {gap.Lost} observations of subscription '{gap.SubscriptionId}' after batch {gap.AfterBatchSequence} ({gap.Reason}) and closed it. Subscribe again with a snapshot.",
                    gap: gap));
        }
    }

    private SignalSubscription? Route(HubConnection connection, string? subscriptionId) =>
        subscriptionId is not null && subscriptions.TryGetValue(subscriptionId, out var subscription) && ReferenceEquals(subscription.Connection, connection)
            ? subscription
            : null;

    private void Interrupt(HubConnection connection, Exception? cause)
    {
        foreach (var subscription in subscriptions.Values)
        {
            if (ReferenceEquals(subscription.Connection, connection))
            {
                // The gateway released it together with the connection; nothing to unsubscribe.
                subscription.TakeRegistration();
                Close(
                    subscription,
                    SubscriptionStatus.Interrupted,
                    new MoavConnectionException(
                        $"The real-time connection was lost; subscription '{subscription.SubscriptionId}' is not restored after reconnect. Subscribe again once connected.",
                        cause));
            }
        }
    }

    private async Task TearDownAsync()
    {
        HubConnection? connection;
        lock (gate)
        {
            connection = hub;
            hub = null;
            connectedInfo = null;
        }

        if (connection is null)
        {
            return;
        }

        foreach (var subscription in subscriptions.Values)
        {
            if (ReferenceEquals(subscription.Connection, connection))
            {
                // Stopping the connection releases every subscription on the gateway.
                subscription.TakeRegistration();
                Close(subscription, SubscriptionStatus.Closed, null);
            }
        }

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

    private bool Close(SignalSubscription subscription, SubscriptionStatus status, Exception? error)
    {
        subscriptions.TryRemove(new KeyValuePair<string, SignalSubscription>(subscription.SubscriptionId, subscription));
        return subscription.Terminate(status, error);
    }

    private void Discard(SignalSubscription subscription)
    {
        subscription.TakeRegistration();
        Close(subscription, SubscriptionStatus.Closed, null);
    }

    private void CancelPendingConnect()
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
            pending.Abort.Cancel();
        }
        catch (ObjectDisposedException)
        {
            // The attempt finished meanwhile.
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
            token => rest.GetAsync<Page<T>>(
                RestTransport.Query(path, ("providerId", providerId), ("limit", limit?.ToString(CultureInfo.InvariantCulture)), ("cursor", cursor)),
                token),
            cancellationToken);

    private async IAsyncEnumerable<T> EnumerateAsync<T>(string path, string? providerId, int? pageSize, [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        ThrowIfDisposed();
        string? cursor = null;
        do
        {
            var page = await GetPageAsync<T>(path, providerId, pageSize, cursor, cancellationToken).ConfigureAwait(false);
            foreach (var item in page.Items)
            {
                yield return item;
            }

            cursor = page.HasMore ? page.NextCursor : null;
        }
        while (cursor is not null);
    }

    private void ThrowIfDisposed() => ObjectDisposedException.ThrowIf(Volatile.Read(ref disposed) == 1, this);

    private static ObjectDisposedException DisposedError() => new(nameof(CommunicationClient));

    [GeneratedRegex(@"(?<code>[A-Z][A-Z0-9]*(?:_[A-Z0-9]+)+): (?<detail>.*)\z", RegexOptions.Singleline | RegexOptions.CultureInvariant)]
    private static partial Regex HubErrorCodePattern();

    [LoggerMessage(Level = LogLevel.Information, Message = "Connected to {HubUri} (gateway session {GatewaySessionId})")]
    private static partial void LogConnected(ILogger logger, Uri hubUri, string gatewaySessionId);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Real-time connection lost, reconnecting: {Reason}. Subscriptions are interrupted.")]
    private static partial void LogReconnecting(ILogger logger, string? reason);

    [LoggerMessage(Level = LogLevel.Information, Message = "Real-time connection re-established; interrupted subscriptions must be renewed")]
    private static partial void LogReconnected(ILogger logger);

    [LoggerMessage(Level = LogLevel.Debug, Message = "Subscribed {SubscriptionId} to {StreamCount} streams (generation {Generation})")]
    private static partial void LogSubscribed(ILogger logger, string subscriptionId, int streamCount, long generation);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Subscription {SubscriptionId} faulted: buffer of {Capacity} batches overflowed")]
    private static partial void LogOverflow(ILogger logger, string subscriptionId, int capacity);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Delivery gap on {SubscriptionId}: {Lost} observations lost ({Reason}), closed={Closed}")]
    private static partial void LogGap(ILogger logger, string subscriptionId, long lost, string reason, bool closed);

    [LoggerMessage(Level = LogLevel.Debug, Message = "Releasing subscription {SubscriptionId} on the gateway failed")]
    private static partial void LogReleaseFailed(ILogger logger, string subscriptionId, Exception exception);

    [LoggerMessage(Level = LogLevel.Debug, Message = "Stopping the hub connection failed")]
    private static partial void LogStopFailed(ILogger logger, Exception exception);

    private sealed record CachedCatalog(EntityTagHeaderValue ETag, CatalogManifest Manifest);

    private sealed class ConnectAttempt(CancellationTokenSource abort)
    {
        public CancellationTokenSource Abort { get; } = abort;

        public volatile bool CancelledByDisconnect;
    }
}
