using Moav.Contracts.Catalog;
using Moav.Contracts.Identity;
using Moav.Contracts.Observations;
using Moav.Contracts.Subscriptions;
using Moav.Contracts.System;

namespace Moav.Client;

/// <summary>State of the client's real-time connection.</summary>
public enum ConnectionStatus
{
    /// <summary>Not connected. REST calls still work.</summary>
    Disconnected,

    /// <summary>A <see cref="ICommunicationClient.ConnectAsync"/> attempt is running.</summary>
    Connecting,

    /// <summary>Connected; subscriptions can be made.</summary>
    Connected,

    /// <summary>
    /// The connection was lost and automatic reconnect is running, or it was re-established and compatibility is being verified.
    /// Existing subscriptions are interrupted.
    /// </summary>
    Reconnecting,

    /// <summary>The client was disposed.</summary>
    Disposed,

    /// <summary>
    /// The gateway's API version is not compatible (found by <see cref="ICommunicationClient.ConnectAsync"/> or after an automatic
    /// reconnect). Automatic reconnect has stopped; subscribing throws <see cref="MoavCompatibilityException"/>.
    /// <see cref="ICommunicationClient.ConnectAsync"/> checks again.
    /// </summary>
    Incompatible,
}

/// <summary>
/// Client for one Moav gateway: REST discovery, current state, history and export, plus live signal and report subscriptions.
/// Thread-safe; one long-lived instance can serve many concurrent callers (BFF usage). REST works without
/// <see cref="ConnectAsync"/>. After <see cref="IAsyncDisposable.DisposeAsync"/> every member throws
/// <see cref="ObjectDisposedException"/>.
/// </summary>
/// <remarks>
/// Failures surface as <see cref="MoavApiException"/> (gateway error responses), <see cref="MoavCompatibilityException"/>,
/// <see cref="MoavSubscriptionException"/> and <see cref="MoavConnectionException"/> (transport failures and timeouts).
/// Cancelling a caller token surfaces as <see cref="OperationCanceledException"/>.
/// </remarks>
public partial interface ICommunicationClient : IAsyncDisposable
{
    /// <summary>State of the real-time connection.</summary>
    ConnectionStatus Status { get; }

    /// <summary>System information read by the last successful <see cref="ConnectAsync"/>, or null.</summary>
    SystemInfo? ConnectedSystemInfo { get; }

    /// <summary><c>GET /api/v1/system/info</c>.</summary>
    Task<SystemInfo> GetSystemInfoAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// <c>GET /api/v1/catalog</c>. The manifest is cached by ETag per view; later calls send <c>If-None-Match</c> and return the
    /// cached manifest on 304.
    /// </summary>
    /// <param name="includeSchemas">Request the full view including report schemas.</param>
    /// <param name="cancellationToken">Cancellation.</param>
    Task<CatalogManifest> GetCatalogAsync(bool includeSchemas = false, CancellationToken cancellationToken = default);

    /// <summary><c>GET /api/v1/signals</c>: one page of signal descriptors.</summary>
    Task<Page<SignalDescriptor>> GetSignalsAsync(string? providerId = null, int? limit = null, string? cursor = null, CancellationToken cancellationToken = default);

    /// <summary>Every signal descriptor, following page cursors.</summary>
    /// <param name="providerId">Optional source filter.</param>
    /// <param name="pageSize">Items per request; null uses the gateway default.</param>
    /// <param name="cancellationToken">Cancellation.</param>
    IAsyncEnumerable<SignalDescriptor> EnumerateSignalsAsync(string? providerId = null, int? pageSize = null, CancellationToken cancellationToken = default);

    /// <summary><c>GET /api/v1/signals/{id}</c>. Specify <paramref name="providerId"/> when several sources declare the ID.</summary>
    Task<SignalDescriptor> GetSignalAsync(string signalId, string? providerId = null, CancellationToken cancellationToken = default);

    /// <summary><c>GET /api/v1/entities</c>: one page of entity descriptors.</summary>
    Task<Page<EntityDescriptor>> GetEntitiesAsync(string? providerId = null, int? limit = null, string? cursor = null, CancellationToken cancellationToken = default);

    /// <summary>Every entity descriptor, following page cursors.</summary>
    /// <param name="providerId">Optional source filter.</param>
    /// <param name="pageSize">Items per request; null uses the gateway default.</param>
    /// <param name="cancellationToken">Cancellation.</param>
    IAsyncEnumerable<EntityDescriptor> EnumerateEntitiesAsync(string? providerId = null, int? pageSize = null, CancellationToken cancellationToken = default);

    /// <summary><c>GET /api/v1/entities/{id}?providerId=</c>. Entity IDs are local to their provider.</summary>
    Task<EntityDescriptor> GetEntityAsync(string providerId, string entityId, CancellationToken cancellationToken = default);

    /// <summary><c>GET /api/v1/reports</c>: one page of report descriptors.</summary>
    Task<Page<ReportDescriptor>> GetReportsAsync(string? providerId = null, int? limit = null, string? cursor = null, CancellationToken cancellationToken = default);

    /// <summary><c>GET /api/v1/reports/{id}</c>.</summary>
    Task<ReportDescriptor> GetReportAsync(string reportId, string? providerId = null, CancellationToken cancellationToken = default);

    /// <summary><c>POST /api/v1/current/signals/query</c>: authoritative current state of explicit streams.</summary>
    Task<CurrentSignalsResult> QueryCurrentSignalsAsync(IReadOnlyList<StreamKey> streams, CancellationToken cancellationToken = default);

    /// <summary>
    /// Starts real-time communication after checking API compatibility with <c>/system/info</c>. Transient failures (network
    /// errors, 408, 429, 502, 503, 504) are retried immediately and after 1, 2, 5, 10 and 30 seconds, or after a longer
    /// <c>Retry-After</c>, within the connect timeout; other statuses fail at once. Concurrent calls share one attempt. Returns
    /// immediately when connected and verified; while an automatic reconnect or its compatibility check is in progress it waits
    /// for the outcome, within the connect timeout.
    /// </summary>
    /// <exception cref="MoavCompatibilityException">The gateway's API major differs.</exception>
    /// <exception cref="MoavApiException">The gateway answered with a permanent error status.</exception>
    /// <exception cref="MoavConnectionException">The gateway is unreachable, the attempt timed out or the reconnect was not verified.</exception>
    Task ConnectAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// Cancels a connection attempt in progress, closes every subscription and the real-time connection. The client can connect
    /// again. Cancelling the token stops waiting; the stop continues.
    /// </summary>
    Task DisconnectAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// Subscribes to explicit signal streams. Returns once the <c>SubscriptionAck</c> event accepted the subscription, the
    /// invocation result confirmed it and, when requested, a complete and valid snapshot arrived. While reconnecting it first waits
    /// for a verified connection. A null or empty <see cref="SubscribeSignalsRequest.SubscriptionId"/> is replaced by a generated ID.
    /// </summary>
    /// <exception cref="InvalidOperationException">Not connected.</exception>
    /// <exception cref="MoavCompatibilityException">The gateway was found incompatible.</exception>
    /// <exception cref="MoavSubscriptionException">Rejected streams (see <see cref="MoavSubscriptionException.Rejections"/>), a request-level code, or <see cref="MoavSubscriptionException.ProtocolErrorCode"/>.</exception>
    Task<ISignalSubscription> SubscribeSignalsAsync(SubscribeSignalsRequest request, CancellationToken cancellationToken = default);

    /// <summary>Subscribes to explicit signal streams with optional settings.</summary>
    Task<ISignalSubscription> SubscribeSignalsAsync(IReadOnlyList<StreamKey> streams, SignalSubscriptionOptions? options = null, CancellationToken cancellationToken = default);

    /// <summary>
    /// Closes the handle and releases the subscription on the gateway, waiting for the gateway's confirmation. Idempotent.
    /// Cancelling the token stops waiting, not the release; its ID stays reserved until the release finishes.
    /// </summary>
    Task UnsubscribeAsync(ISignalSubscription subscription, CancellationToken cancellationToken = default);
}
