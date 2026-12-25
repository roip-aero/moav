using System.Collections.Concurrent;
using System.Text.Json;
using Microsoft.AspNetCore.SignalR;
using Microsoft.AspNetCore.SignalR.Client;
using Microsoft.Extensions.Logging;
using Moav.Client.Internal;
using Moav.Contracts.Subscriptions;
using Moav.Contracts.System;

namespace Moav.Client;

/// <summary>
/// One live health subscription with its own gateway registration and consumer callback. The callback receives the complete
/// health each time it differs from what the callback last received. Calls for one handle never overlap. While a call runs,
/// only the newest state waits, so a slow consumer skips intermediate states instead of queueing them. A callback that throws
/// is logged and the handle stays live. After a reconnect the handle is restored and reconciled with
/// <c>GET /system/health</c>; an unchanged state is not repeated. Dispose the handle to release it. Thread-safe.
/// </summary>
public interface IHealthSubscription : IAsyncDisposable
{
    /// <summary>
    /// <see cref="SubscriptionStatus.Pending"/> until accepted, then <see cref="SubscriptionStatus.Live"/>;
    /// <see cref="SubscriptionStatus.Interrupted"/> while the connection is lost, <see cref="SubscriptionStatus.Recovering"/>
    /// while it is being registered again, and finally <see cref="SubscriptionStatus.Closed"/> or
    /// <see cref="SubscriptionStatus.Faulted"/>.
    /// </summary>
    SubscriptionStatus Status { get; }

    /// <summary>The health last handed to the callback, or null. It may be out of date while the handle is not live.</summary>
    SystemHealth? Current { get; }

    /// <summary>Why the handle is <see cref="SubscriptionStatus.Faulted"/>, or null.</summary>
    Exception? Failure { get; }

    /// <summary>Completes when the handle is terminal: successfully when closed, faulted with <see cref="Failure"/> otherwise.</summary>
    Task Completion { get; }

    /// <summary>
    /// Stops delivery and waits until the gateway confirmed the release (or the connection closed). Cancelling the token stops
    /// waiting, not the release. Does not wait for a running callback. Idempotent.
    /// </summary>
    Task UnsubscribeAsync(CancellationToken cancellationToken = default);
}

public partial interface ICommunicationClient
{
    /// <summary><c>GET /api/v1/system/health</c>: aggregate, component and source health. Works without a connection.</summary>
    Task<SystemHealth> GetSystemHealthAsync(CancellationToken cancellationToken = default) => throw new NotSupportedException();

    /// <summary><c>GET /api/v1/system/provider</c>: the configured adapter and its sources.</summary>
    Task<ProviderStatus> GetProviderStatusAsync(CancellationToken cancellationToken = default) => throw new NotSupportedException();

    /// <summary><c>GET /api/v1/system/diagnostics</c>: operational counters.</summary>
    Task<SystemDiagnostics> GetSystemDiagnosticsAsync(CancellationToken cancellationToken = default) => throw new NotSupportedException();

    /// <summary>
    /// Subscribes to health on the shared connection and returns once the gateway accepted. The current state follows through
    /// <paramref name="onChange"/>, whose token is cancelled when the handle ends. <paramref name="cancellationToken"/> only
    /// cancels this call; dispose the returned handle to end the subscription.
    /// </summary>
    /// <exception cref="InvalidOperationException">Not connected.</exception>
    /// <exception cref="MoavSubscriptionException">The gateway rejected the subscription.</exception>
    /// <exception cref="MoavConnectionException">The connection was lost or the gateway did not answer in time.</exception>
    Task<IHealthSubscription> SubscribeHealthAsync(Func<SystemHealth, CancellationToken, Task> onChange,
        CancellationToken cancellationToken = default) => throw new NotSupportedException();
}

public sealed partial class CommunicationClient
{
    // Keyed by the wire ID of the current registration; each registration uses a fresh one.
    private readonly ConcurrentDictionary<string, HealthSubscription> healthRoutes = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<HealthSubscription, byte> healthHandles = new();

    /// <inheritdoc />
    public Task<SystemHealth> GetSystemHealthAsync(CancellationToken cancellationToken = default) =>
        RestAsync(async token => HealthWire.Health(await rest.GetAsync<JsonElement>("system/health", token).ConfigureAwait(false)),
            cancellationToken);

    /// <inheritdoc />
    public Task<ProviderStatus> GetProviderStatusAsync(CancellationToken cancellationToken = default) =>
        RestAsync(async token => HealthWire.Provider(await rest.GetAsync<JsonElement>("system/provider", token).ConfigureAwait(false)),
            cancellationToken);

    /// <inheritdoc />
    public Task<SystemDiagnostics> GetSystemDiagnosticsAsync(CancellationToken cancellationToken = default) =>
        RestAsync(async token => HealthWire.Diagnostics(await rest.GetAsync<JsonElement>("system/diagnostics", token).ConfigureAwait(false)),
            cancellationToken);

    /// <inheritdoc />
    public async Task<IHealthSubscription> SubscribeHealthAsync(Func<SystemHealth, CancellationToken, Task> onChange,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(onChange);
        ThrowIfDisposed();
        cancellationToken.ThrowIfCancellationRequested();
        using var timeout = options.RequestTimeout == Timeout.InfiniteTimeSpan
            ? new CancellationTokenSource()
            : new CancellationTokenSource(options.RequestTimeout, time);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(timeout.Token, lifetime.Token, cancellationToken);
        HealthSubscription handle;
        try
        {
            var (connection, version) = await AcquireConnectionAsync(linked.Token, cancellationToken).ConfigureAwait(false);
            lock (gate)
            {
                if (!IsCurrent(connection, version))
                {
                    throw new MoavConnectionException("Connection lost before the health subscription.");
                }

                handle = new HealthSubscription(connection, onChange, options.RequestTimeout, time, LogHealthCallbackFailed);
                healthHandles[handle] = 0;
                handle.Worker = RunHealthAsync(handle);
            }
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested && lifetime.IsCancellationRequested)
        {
            throw DisposedError();
        }

        try
        {
            await handle.Ready.Task.WaitAsync(linked.Token).ConfigureAwait(false);
            return handle;
        }
        catch (OperationCanceledException ex) when (!cancellationToken.IsCancellationRequested)
        {
            await handle.DisposeAsync().ConfigureAwait(false);
            ThrowIfDisposed();
            if (timeout.IsCancellationRequested)
            {
                throw new MoavConnectionException("Health subscription timed out.", ex);
            }

            throw new MoavConnectionException("The health subscription was closed before it was accepted.", ex);
        }
        catch
        {
            await handle.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    private async Task RunHealthAsync(HealthSubscription handle)
    {
        await Task.CompletedTask.ConfigureAwait(ConfigureAwaitOptions.ForceYielding);
        var connection = handle.Connection;
        var stop = handle.Stopped;
        var registered = false;
        try
        {
            while (!stop.IsCancellationRequested)
            {
                long version;
                HubConnection active;
                try
                {
                    (active, version) = await AcquireConnectionAsync(stop, stop).ConfigureAwait(false);
                }
                catch (MoavConnectionLimitException)
                {
                    // Reconnecting continues with backoff; wait for its next outcome.
                    continue;
                }
                catch (Exception) when (IsDetached(connection))
                {
                    // Disconnect, disposal or a failed verification closes the handle and decides its outcome.
                    await Task.Delay(Timeout.InfiniteTimeSpan, stop).ConfigureAwait(false);
                    break;
                }

                var session = ConnectedSystemInfo?.GatewaySessionId;
                var ended = EpochEndedToken();
                if (active != connection)
                {
                    break;
                }

                if (!IsCurrent(connection, version))
                {
                    continue;
                }

                if (string.IsNullOrWhiteSpace(session))
                {
                    throw new MoavConnectionException("Missing gateway session for health subscription.");
                }

                using var registration = CancellationTokenSource.CreateLinkedTokenSource(stop, ended);
                var id = Guid.NewGuid().ToString("N");
                var release = true;
                handle.BeginRegistration(id, session);
                healthRoutes[id] = handle;
                try
                {
                    SubscriptionAck ack;
                    using (var timeout = options.RequestTimeout == Timeout.InfiniteTimeSpan
                        ? new CancellationTokenSource()
                        : new CancellationTokenSource(options.RequestTimeout, time))
                    using (var invocation = CancellationTokenSource.CreateLinkedTokenSource(registration.Token, timeout.Token))
                    {
                        ack = await connection.InvokeAsync<SubscriptionAck>(HubNames.SubscribeHealth, new SubscribeHealthRequest(id), invocation.Token).ConfigureAwait(false);
                    }

                    if (ack is not { Accepted: true, Generation: > 0 } || ack.SubscriptionId != id || ack.GatewaySessionId != session)
                    {
                        release = ack is { Accepted: true };
                        throw new MoavSubscriptionException(id, MoavSubscriptionException.ProtocolErrorCode, "Invalid health acknowledgement.");
                    }

                    registration.Token.ThrowIfCancellationRequested();
                    handle.Confirm(ack.Generation);
                    handle.Set(SubscriptionStatus.Live);
                    handle.Ready.TrySetResult();
                    if (registered)
                    {
                        await ReconcileHealthAsync(handle, registration.Token).ConfigureAwait(false);
                    }

                    registered = true;
                    await Task.Delay(Timeout.InfiniteTimeSpan, registration.Token).ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    // A failed invocation can be observed before the connection loss that caused it.
                    ReconcileCurrent();
                    if (!ended.IsCancellationRequested && !stop.IsCancellationRequested && connection.State == HubConnectionState.Connected)
                    {
                        if (ex is HubException)
                        {
                            release = false;
                            var (code, detail) = ParseHubError(ex.Message);
                            throw new MoavSubscriptionException(id, code, detail, null, ex);
                        }

                        throw;
                    }
                }
                finally
                {
                    healthRoutes.TryRemove(id, out _);
                    if (!stop.IsCancellationRequested && ended.IsCancellationRequested)
                    {
                        handle.Set(SubscriptionStatus.Interrupted);
                    }

                    if (release)
                    {
                        try
                        {
                            await ReleaseWatchAsync(connection, version, id, ended).ConfigureAwait(false);
                        }
                        catch (OperationCanceledException) when (ended.IsCancellationRequested)
                        {
                            // The gateway released it with the connection.
                        }
                    }
                }

                if (!stop.IsCancellationRequested)
                {
                    handle.Set(SubscriptionStatus.Recovering);
                }
            }
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested)
        {
            // Closed by the caller or the client.
        }
        catch (Exception ex)
        {
            var error = ex as MoavException ?? new MoavConnectionException("Health subscription interrupted.", ex);
            handle.Close(error);
        }
        finally
        {
            handle.Close();
            healthHandles.TryRemove(handle, out _);
        }
    }

    /// <summary>
    /// Reads authoritative health for a restored handle, retrying transient failures. A hub event that arrives meanwhile is at
    /// least as new, so the read is then dropped.
    /// </summary>
    private async Task ReconcileHealthAsync(HealthSubscription handle, CancellationToken token)
    {
        var events = handle.Events;
        for (var retry = 0; handle.Events == events; retry++)
        {
            try
            {
                var health = await GetSystemHealthAsync(token).ConfigureAwait(false);
                handle.OfferIfNoEventSince(events, health);
                return;
            }
            catch (MoavException ex)
            {
                LogHealthReconcileFailed(logger, ex);
                if (ex is MoavApiException api && !RestTransport.IsTransient(api.Status))
                {
                    // Events still keep the handle current.
                    return;
                }
            }

            await ReconnectPolicy.DelayAsync(ReconnectPolicy.NextDelay(retry + 1), time, token).ConfigureAwait(false);
        }
    }

    private void OnHealthChanged(HubConnection connection, JsonElement payload)
    {
        if (payload.ValueKind != JsonValueKind.Object || !payload.TryGetProperty("subscriptionId", out var id)
            || id.ValueKind != JsonValueKind.String || !healthRoutes.TryGetValue(id.GetString()!, out var handle)
            || handle.Connection != connection)
        {
            Interlocked.Increment(ref unroutedEvents);
            return;
        }

        try
        {
            if (!handle.TryChange(HealthWire.Changed(payload)))
            {
                Interlocked.Increment(ref unroutedEvents);
            }
        }
        catch (MoavConnectionException ex)
        {
            handle.Close(new MoavSubscriptionException(id.GetString()!, MoavSubscriptionException.ProtocolErrorCode,
                "Protocol error: " + ex.Message, null, ex));
        }
    }

    private bool IsDetached(HubConnection connection)
    {
        lock (gate)
        {
            return !ReferenceEquals(hub, connection);
        }
    }

    private Task CloseHealthAsync(HubConnection connection, Exception? error)
    {
        var active = healthHandles.Keys.Where(handle => handle.Connection == connection).ToArray();
        foreach (var handle in active)
        {
            handle.Close(error);
        }

        return Task.WhenAll(active.Select(handle => handle.Worker));
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "A health callback failed")]
    private partial void LogHealthCallbackFailed(Exception exception);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Reading health to reconcile a restored subscription failed")]
    private static partial void LogHealthReconcileFailed(ILogger logger, Exception exception);
}
