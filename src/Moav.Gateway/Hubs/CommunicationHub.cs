using Microsoft.AspNetCore.SignalR;
using Moav.Contracts.Errors;
using Moav.Contracts.Requests;
using Moav.Contracts.Subscriptions;

namespace Moav.Gateway.Hubs;

/// <summary>
/// Thin live-delivery hub at <c>/hubs/v1/communication</c> (<see cref="HubNames.Route"/>). Every method delegates to
/// <see cref="SubscriptionDispatcher"/>; REST remains the authoritative way to query state (ADR-008).
/// </summary>
internal sealed class CommunicationHub(SubscriptionDispatcher dispatcher) : Hub
{
    /// <summary><see cref="HubCallerContext.Items"/> key holding the connection generation.</summary>
    public const string GenerationKey = "moav.generation";

    /// <inheritdoc />
    public override Task OnConnectedAsync()
    {
        // A connection that arrives while the gateway stops (for example a client reconnecting automatically) is aborted
        // at once, so the server never waits for it until the shutdown deadline.
        // Negotiation already refuses a full gateway (ConnectionCeiling). This covers connections that raced for the last
        // slot or skipped negotiation: SignalR closes them with this message and does not allow them to reconnect.
        Context.Items[GenerationKey] = dispatcher.Connect(Context.ConnectionId, Context.Abort) ??
            throw new HubException($"{ErrorCodes.ConnectionLimitExceeded}: {ConnectionCeiling.Detail}");
        return base.OnConnectedAsync();
    }

    /// <summary>Subscribes this connection to an explicit list of signal streams.</summary>
    /// <remarks>
    /// <para>Invalid streams are rejected atomically: the acknowledgement has <c>accepted: false</c>, lists every rejected
    /// stream with its reason, and nothing is registered. Request-level failures throw a <see cref="HubException"/> whose
    /// message starts with the error code, e.g. <c>DUPLICATE_SUBSCRIPTION: ...</c>, <c>LIMIT_EXCEEDED: ...</c>,
    /// <c>VALIDATION_FAILED: ...</c> or <c>PROVIDER_UNAVAILABLE: ...</c>.</para>
    /// <para>Message order on the wire (api.md): on acceptance this method first sends the <c>SubscriptionAck</c> event (the
    /// same payload as the invocation result), then, when <c>includeSnapshot</c> is true, one or more <c>Snapshot</c> chunks
    /// (at most 100 states each, at least one chunk even when empty) followed by <c>SnapshotComplete</c> carrying the
    /// boundary sequence. Only then does the subscription's delivery loop start, so <c>SignalBatch</c> events contain only
    /// observations admitted after the boundary. The invocation result repeats the acknowledgement. If the subscription's
    /// bounded queue loses observations, a <c>DeliveryGap</c> (reason <c>queueOverflow</c>, <c>closed: true</c>) is sent and the
    /// subscription is closed; the client resubscribes with a snapshot.</para>
    /// </remarks>
    [HubMethodName(HubNames.SubscribeSignals)]
    public Task<SubscriptionAck> SubscribeSignals(SubscribeSignalsRequest request) =>
        dispatcher.SubscribeAsync(Context.ConnectionId, request, Clients.Caller, Context.ConnectionAborted);

    [HubMethodName(HubNames.SubscribeHealth)]
    public Task<SubscriptionAck> SubscribeHealth(SubscribeHealthRequest request) =>
        dispatcher.SubscribeHealthAsync(Context.ConnectionId, request, Clients.Caller, Context.ConnectionAborted);

    [HubMethodName(HubNames.SubscribeReports)]
    public Task<ReportSubscriptionAck> SubscribeReports(SubscribeReportsRequest request) =>
        dispatcher.SubscribeReportsAsync(Context.ConnectionId, request, Clients.Caller, Context.ConnectionAborted);

    [HubMethodName(HubNames.UpdateSignalSubscription)]
    public Task<SubscriptionAck> UpdateSignalSubscription(UpdateSignalSubscriptionRequest request) =>
        dispatcher.UpdateSignalsAsync(Context.ConnectionId, request, Clients.Caller, Context.ConnectionAborted);

    [HubMethodName(HubNames.UpdateReportSubscription)]
    public Task<ReportSubscriptionAck> UpdateReportSubscription(UpdateReportSubscriptionRequest request) =>
        dispatcher.UpdateReportsAsync(Context.ConnectionId, request, Clients.Caller, Context.ConnectionAborted);

    /// <summary>Subscribes this connection to committed request revisions, by request IDs, correlation IDs or all.</summary>
    /// <remarks>
    /// An invalid filter, duplicate ID or exceeded limit returns <c>accepted: false</c> and registers nothing. An accepted
    /// subscription sends <c>RequestSubscriptionAck</c> before any <c>RequestChanged</c>. Nothing is replayed: read REST after
    /// the acknowledgement, and again after a <c>DeliveryGap</c>, which closes the subscription.
    /// </remarks>
    [HubMethodName(HubNames.SubscribeRequests)]
    public Task<RequestSubscriptionAck> SubscribeRequests(SubscribeRequestsRequest request) =>
        dispatcher.SubscribeRequestsAsync(Context.ConnectionId, request, Clients.Caller, Context.ConnectionAborted);

    /// <summary>Releases a subscription of this connection. Returns false when it was not registered.</summary>
    [HubMethodName(HubNames.Unsubscribe)]
    public bool Unsubscribe(string subscriptionId) => dispatcher.Unsubscribe(Context.ConnectionId, subscriptionId);

    /// <inheritdoc />
    public override async Task OnDisconnectedAsync(Exception? exception)
    {
        await dispatcher.DisconnectAsync(Context.ConnectionId).ConfigureAwait(false);
        await base.OnDisconnectedAsync(exception).ConfigureAwait(false);
    }
}
