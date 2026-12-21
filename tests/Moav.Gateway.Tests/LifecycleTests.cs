using System.Diagnostics;
using Microsoft.AspNetCore.SignalR.Client;
using Microsoft.Extensions.Options;
using Moav.Contracts.Identity;
using Moav.Contracts.Subscriptions;
using Moav.Gateway.Runtime;

namespace Moav.Gateway.Tests;

/// <summary>Subscription release and shutdown, each on its own gateway so global counts are exact.</summary>
public sealed class LifecycleTests
{
    private const string ProviderA = "demo.uav-a";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Unsubscribe_and_disconnect_leave_no_registrations_or_delivery_loops()
    {
        await using var factory = new ProviderGatewayFactory();
        await factory.WaitUntilReadyAsync();
        var live = factory.Runtime.Data!.Live;
        var dispatcher = factory.Dispatcher;

        var connection = factory.CreateHubConnection();
        var recorder = new HubRecorder(connection);
        await connection.StartAsync(Ct);
        await SubscribeAsync(connection, new SubscribeSignalsRequest("one", [new StreamKey(ProviderA, "unit-a", "a.level")], DeliveryMode.EveryObservation));
        await SubscribeAsync(connection, new SubscribeSignalsRequest("two", [new StreamKey(ProviderA, "unit-a2", "a.reading-x"), new StreamKey(ProviderA, "unit-a", "a.level")]));
        await recorder.NextAsync<SubscriptionAck>("two");
        await recorder.NextAsync<SnapshotChunk>("two");

        Assert.Equal(2, live.SubscriptionCount);
        Assert.Equal(2, live.InterestedStreamCount);
        await Eventually.TrueAsync(() => dispatcher.ActiveDeliveryLoops == 2, "two delivery loops");

        Assert.True(await connection.InvokeAsync<bool>(HubNames.Unsubscribe, "one", Ct));
        Assert.False(await connection.InvokeAsync<bool>(HubNames.Unsubscribe, "one", Ct));
        Assert.Equal(1, live.SubscriptionCount);
        await Eventually.TrueAsync(() => dispatcher.ActiveDeliveryLoops == 1, "the released loop to end");

        await connection.DisposeAsync();

        await Eventually.TrueAsync(
            () => live.SubscriptionCount == 0 && live.InterestedStreamCount == 0 && dispatcher.ActiveDeliveryLoops == 0 && dispatcher.ConnectionCount == 0,
            "every registration to be released after disconnect");
    }

    [Fact]
    public async Task Disposing_the_host_stops_ingestion_and_releases_the_provider_within_the_deadline()
    {
        var factory = new ProviderGatewayFactory();
        GatewayRuntime runtime;
        HubConnection? connection = null;
        try
        {
            await factory.WaitUntilReadyAsync();
            runtime = factory.Runtime;
            connection = factory.CreateHubConnection();
            var recorder = new HubRecorder(connection);
            await connection.StartAsync(Ct);
            await SubscribeAsync(connection, new SubscribeSignalsRequest("s", [new StreamKey(ProviderA, "unit-a", "a.level")], DeliveryMode.EveryObservation, IncludeSnapshot: false));

            // Shut down while observations are flowing to a live subscriber.
            await recorder.NextAsync<SubscriptionAck>("s");
            await recorder.NextAsync<SignalBatch>("s");

            var stopwatch = Stopwatch.StartNew();
            await factory.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(15), Ct);
            stopwatch.Stop();

            Assert.True(stopwatch.Elapsed < TimeSpan.FromSeconds(15), $"Shutdown took {stopwatch.Elapsed}.");
        }
        finally
        {
            if (connection is not null)
            {
                await connection.DisposeAsync();
            }

            await factory.DisposeAsync();
        }

        Assert.Equal(RuntimeStatus.Stopped, runtime.Status.Status);
        Assert.True(runtime.ProviderReleased);
        Assert.Equal(0, runtime.Data!.Live.SubscriptionCount);
        Assert.Equal(0, runtime.Data.Live.InterestedStreamCount);
        Assert.True(runtime.Data.Processor.Counters.Accepted > 0);
    }

    [Theory]
    [InlineData("Provider:IntervalMs", "0", "Provider:IntervalMs")]
    [InlineData("Provider:BufferCapacity", "100000", "Provider:BufferCapacity")]
    [InlineData("Provider:InstanceId", "Not Valid", "Provider:InstanceId")]
    [InlineData("Provider:Type", "Bogus", "Provider:Type")]
    [InlineData("Ingestion:ChannelCapacity", "0", "Ingestion:ChannelCapacity")]
    public void Invalid_options_fail_startup_with_the_option_path(string key, string value, string path)
    {
        using var factory = new ConfiguredFactory(new() { [key] = value });

        var error = Assert.ThrowsAny<Exception>(() => factory.Server);

        var messages = string.Join(" | ", Flatten(error).Select(e => e.Message));
        Assert.Contains(path, messages, StringComparison.Ordinal);
        Assert.Contains(Flatten(error), e => e is OptionsValidationException or InvalidOperationException);
    }

    private static IEnumerable<Exception> Flatten(Exception error)
    {
        for (var current = error; current is not null; current = current.InnerException)
        {
            yield return current;
            if (current is AggregateException aggregate)
            {
                foreach (var inner in aggregate.InnerExceptions.SelectMany(Flatten))
                {
                    yield return inner;
                }
            }
        }
    }

    private static Task<SubscriptionAck> SubscribeAsync(HubConnection connection, SubscribeSignalsRequest request) =>
        connection.InvokeAsync<SubscriptionAck>(HubNames.SubscribeSignals, request, Ct).WaitAsync(ProviderGatewayFactory.HangGuard, Ct);

    private sealed class ConfiguredFactory(Dictionary<string, string?> overrides) : ProviderGatewayFactory(overrides);
}
