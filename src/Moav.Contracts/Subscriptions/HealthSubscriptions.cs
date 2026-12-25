using System.Text.Json.Serialization;
using Moav.Contracts.Serialization;
using Moav.Contracts.System;

namespace Moav.Contracts.Subscriptions;

/// <summary>Register for current and subsequent component health on this connection.</summary>
public sealed record SubscribeHealthRequest(string SubscriptionId);

/// <summary>Complete replacement state, including the latest transition of every origin.</summary>
public sealed record HealthChanged(string GatewaySessionId,
    [property: JsonConverter(typeof(Int64StringJsonConverter))] long Generation,
    string SubscriptionId, SystemHealth Health);
