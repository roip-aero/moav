using System.Net;
using Microsoft.AspNetCore.SignalR;
using Microsoft.AspNetCore.SignalR.Client;
using Moav.Client.Internal;
using Moav.Contracts.Errors;

namespace Moav.Client.Tests;

/// <summary>The gateway's connection ceiling reaches SDK callers as a typed error and never causes a tight retry loop.</summary>
public sealed class ConnectionLimitTests : IAsyncLifetime
{
    private readonly KestrelGateway gateway = new();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public ValueTask InitializeAsync() => gateway.InitializeAsync();

    public async ValueTask DisposeAsync() => await gateway.DisposeAsync();

    [Fact]
    public async Task Connect_fails_at_once_with_a_typed_error_and_succeeds_when_a_slot_is_free()
    {
        gateway.Probe.SetConnectionCeiling(1);
        await using var holder = gateway.CreateSdkClient();
        await holder.ConnectAsync(Ct);
        await Eventually.TrueAsync(() => gateway.Probe.ConnectionCount == 1, "the slot to be taken");
        await using var excess = gateway.CreateSdkClient();

        var error = await Assert.ThrowsAsync<MoavConnectionLimitException>(() => excess.ConnectAsync(Ct).WaitAsync(KestrelGateway.HangGuard, Ct));

        Assert.Equal(ErrorCodes.ConnectionLimitExceeded, error.Code);
        Assert.Equal(ConnectionStatus.Disconnected, excess.Status);
        Assert.Equal(1, gateway.HubConnectionsAccepted);

        await holder.DisconnectAsync(Ct);
        await Eventually.TrueAsync(() => gateway.Probe.ConnectionCount == 0, "the slot to be released");
        await excess.ConnectAsync(Ct);
        Assert.Equal(ConnectionStatus.Connected, excess.Status);
    }

    [Fact]
    public async Task A_refused_reconnect_reports_the_typed_error_and_keeps_retrying_with_backoff()
    {
        await using var client = gateway.CreateSdkClient();
        await client.ConnectAsync(Ct);
        await Eventually.TrueAsync(() => gateway.Probe.ConnectionCount == 1, "the connection");

        gateway.Probe.SetConnectionCeiling(0);
        gateway.AbortHubConnections();
        await Eventually.TrueAsync(() => client.Status == ConnectionStatus.Reconnecting, "the loss to be noticed");

        await Assert.ThrowsAsync<MoavConnectionLimitException>(() => client.ConnectAsync(Ct).WaitAsync(KestrelGateway.HangGuard, Ct));
        Assert.Equal(ConnectionStatus.Reconnecting, client.Status);

        gateway.Probe.SetConnectionCeiling(30);
        await Eventually.TrueAsync(() => client.Status == ConnectionStatus.Connected, "the reconnect once a slot is free");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void The_reconnect_policy_never_retries_a_full_gateway_immediately(bool negotiationRefused)
    {
        var reported = new List<MoavConnectionLimitException>();
        Exception reason = negotiationRefused
            ? new HttpRequestException("refused", null, HttpStatusCode.TooManyRequests)
            : new HubException($"Connection closed with an error. HubException: {ErrorCodes.ConnectionLimitExceeded}: full");

        var delay = new ReconnectPolicy(reported.Add).NextRetryDelay(new RetryContext { PreviousRetryCount = 0, RetryReason = reason });

        Assert.Equal(ReconnectPolicy.MinimumLimitDelay, delay);
        Assert.Same(reason, Assert.Single(reported).InnerException);
        Assert.Equal(TimeSpan.Zero, new ReconnectPolicy(reported.Add).NextRetryDelay(new RetryContext { RetryReason = new IOException("lost") }));
        Assert.Single(reported);
    }
}
