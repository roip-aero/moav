using System.Text.Json;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.Extensions.DependencyInjection;
using Moav.Contracts.Requests;
using Moav.Contracts.Serialization;

namespace Moav.Client.Tests.Requests.Parity;

public sealed class RequestParityTests
{
    // Longer than the guard, so only the guard's token ever ends a wait.
    private static readonly TimeSpan BeyondGuard = TimeSpan.FromMinutes(2);

    [Fact]
    public async Task SharedOutcomesAcrossIndependentClients()
    {
        using var guard = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        guard.CancelAfter(TimeSpan.FromSeconds(90));
        var token = guard.Token;
        var path = Path.Combine(AppContext.BaseDirectory, "../../../../../scripts/requests/parity.json");
        var cases = JsonSerializer.Deserialize<Scenario[]>(await File.ReadAllTextAsync(path, token), MoavJson.Options)!;
        await using var gateway = new KestrelGateway { Operations = true };
        var address = await StartAsync(gateway, token);
        await using var observer = CreateClient(address);
        await observer.ConnectAsync(token);
        var cancel = cases.Single(c => c.Stage != null);
        await using var watch = await observer.WatchRequestsAsync(correlationIds: [cancel.Submission.CorrelationId!], cancellationToken: token);
        string id;
        await using (var owner = CreateClient(address))
        {
            await owner.ConnectAsync(token);
            await using var handle = await owner.SubmitAsync(cancel.Submission, token);
            id = handle.RequestId;
        }

        // An equivalent submission (reordered input) from another client replays the same durable request.
        await using var replay = await observer.SubmitAsync(cancel.Submission with { Input = cancel.ReplayInput!.Value }, token);
        Assert.True(replay.Acceptance.Replayed);
        Assert.Equal(id, replay.RequestId);
        var invalid = cases.Single(c => c.Error != null);
        var failed = await observer.ExecuteAsync(invalid.Submission, token);
        Check(invalid, failed);
        while (true)
        {
            var change = (await watch.Updates.ReadAsync(token)).Change;
            Assert.NotNull(change);
            Assert.Equal(id, change.RequestId);
            if (change.Progress?.Stage == cancel.Stage && change.Status == RequestStatus.Running)
            {
                break;
            }
        }

        await replay.CancelAsync(token);
        Check(cancel, await replay.WaitAsync(token));
        while (true)
        {
            var change = (await watch.Updates.ReadAsync(token)).Change;
            Assert.NotNull(change);
            Assert.Equal(id, change.RequestId);
            if (change.Status == cancel.Status)
            {
                break;
            }
        }

        Assert.Single(gateway.Invocations, requestId => requestId == id);
        await watch.DisposeAsync();
        Assert.Equal(0, observer.ActiveSubscriptionCount);
        var timeout = cases.Single(c => c.Status == RequestStatus.TimedOut);
        var timedOut = await observer.ExecuteAsync(timeout.Submission, token);
        Check(timeout, timedOut);

        // No hub connection for this client. Establish completion before the first wait.
        await using var offline = CreateClient(address);
        var missed = cases.Single(c => c.Result != null);
        await using var pending = await offline.SubmitAsync(missed.Submission, token);
        await Eventually.TrueAsync(async () => (await observer.GetRequestAsync(pending.RequestId, token)).Outcome != null, "terminal REST detail", BeyondGuard);
        var authoritative = await observer.GetRequestAsync(pending.RequestId, token);
        var recovered = await pending.WaitAsync(token);
        Check(missed, recovered);
        Assert.Equal(authoritative.Revision, recovered.Revision);
        Assert.True(JsonElement.DeepEquals(authoritative.Outcome!.Result!.Value, recovered.Outcome!.Result!.Value));

        // A handle obtained after completion receives no notification and reconciles from REST.
        await using var late = await observer.SubmitAsync(missed.Submission, token);
        Assert.True(late.Acceptance.Replayed);
        var reconciled = await late.WaitAsync(token);
        Check(missed, reconciled);
        Assert.Equal(authoritative.Revision, reconciled.Revision);
        Assert.Equal(0, observer.ActiveSubscriptionCount);

        foreach (var requestId in new[] { id, failed.RequestId, timedOut.RequestId, pending.RequestId })
        {
            Assert.Single(gateway.Invocations, invoked => invoked == requestId);
        }
    }

    // Not KestrelGateway.InitializeAsync and CreateSdkClient: their startup and client timeouts are shorter than the guard.
    private static async Task<Uri> StartAsync(KestrelGateway gateway, CancellationToken token)
    {
        gateway.StartServer();
        var listening = gateway.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.First();
        var address = new Uri(listening.Replace("[::]", "127.0.0.1", StringComparison.Ordinal).TrimEnd('/') + "/");
        using var http = new HttpClient { BaseAddress = address, Timeout = BeyondGuard };
        await Eventually.TrueAsync(
            async () =>
            {
                using var response = await http.GetAsync(new Uri("health/ready", UriKind.Relative), token);
                return response.IsSuccessStatusCode;
            },
            "gateway readiness",
            BeyondGuard);
        return address;
    }

    private static CommunicationClient CreateClient(Uri address) => new(new CommunicationClientOptions
    {
        BaseAddress = address,
        ApplicationId = "client-tests",
        RequestTimeout = BeyondGuard,
        ConnectTimeout = BeyondGuard,
    });

    private static void Check(Scenario scenario, RequestDetail detail)
    {
        Assert.Equal(scenario.Status, detail.Status);
        Assert.NotNull(detail.Outcome);
        if (scenario.Error != null)
        {
            Assert.Equal(scenario.Error, detail.Outcome.Error?.Code);
            Assert.True(detail.Outcome.EffectUncertain);
        }

        if (scenario.Result is { } expected)
        {
            Assert.True(JsonElement.DeepEquals(expected, detail.Outcome.Result!.Value));
        }
    }

    private sealed record Scenario(SubmitRequest Submission, RequestStatus Status, string? Stage = null,
        string? Error = null, JsonElement? Result = null, JsonElement? ReplayInput = null);
}
