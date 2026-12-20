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

    /// <summary>The connection was lost and automatic reconnect is running. Existing subscriptions are interrupted.</summary>
    Reconnecting,

    /// <summary>The client was disposed.</summary>
    Disposed,
}

/// <summary>
/// Client for one Moav gateway: REST discovery and current-state queries, and real-time signal subscriptions over SignalR.
/// Thread-safe; one long-lived instance can serve many concurrent callers (BFF usage). REST works without
/// <see cref="ConnectAsync"/>. After <see cref="IAsyncDisposable.DisposeAsync"/> every member throws
/// <see cref="ObjectDisposedException"/>.
/// </summary>
/// <remarks>
/// Failures surface as <see cref="MoavApiException"/> (gateway error responses), <see cref="MoavCompatibilityException"/>,
/// <see cref="MoavSubscriptionException"/> and <see cref="MoavConnectionException"/> (transport failures and timeouts).
/// Cancelling a caller token surfaces as <see cref="OperationCanceledException"/>.
/// </remarks>
public interface ICommunicationClient : IAsyncDisposable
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
    /// Starts real-time communication after checking API compatibility with <c>/system/info</c>. Concurrent calls share one
    /// attempt; returns immediately when already connected (or reconnecting automatically).
    /// </summary>
    /// <exception cref="MoavCompatibilityException">The gateway's API major differs.</exception>
    /// <exception cref="MoavConnectionException">The gateway is unreachable or the attempt timed out.</exception>
    Task ConnectAsync(CancellationToken cancellationToken = default);

    /// <summary>Closes every subscription and the real-time connection. The client can connect again.</summary>
    Task DisconnectAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// Subscribes to explicit signal streams. Returns once the gateway accepted the subscription and, when requested, the
    /// snapshot is complete. A null or empty <see cref="SubscribeSignalsRequest.SubscriptionId"/> is replaced by a generated ID.
    /// </summary>
    /// <exception cref="InvalidOperationException">Not connected.</exception>
    /// <exception cref="MoavSubscriptionException">Rejected streams (see <see cref="MoavSubscriptionException.Rejections"/>) or a request-level code.</exception>
    Task<ISignalSubscription> SubscribeSignalsAsync(SubscribeSignalsRequest request, CancellationToken cancellationToken = default);

    /// <summary>Subscribes to explicit signal streams with optional settings.</summary>
    Task<ISignalSubscription> SubscribeSignalsAsync(IReadOnlyList<StreamKey> streams, SignalSubscriptionOptions? options = null, CancellationToken cancellationToken = default);

    /// <summary>Releases a subscription on the gateway and closes the handle. Idempotent.</summary>
    Task UnsubscribeAsync(ISignalSubscription subscription, CancellationToken cancellationToken = default);
}
