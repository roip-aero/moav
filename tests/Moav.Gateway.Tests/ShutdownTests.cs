using System.Collections.Concurrent;
using System.Diagnostics;
using Microsoft.AspNetCore.Http.Connections;
using Microsoft.AspNetCore.SignalR.Client;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Moav.Contracts.Identity;
using Moav.Contracts.Serialization;
using Moav.Contracts.Subscriptions;
using Moav.Gateway.Runtime;

namespace Moav.Gateway.Tests;

/// <summary>Shutdown on a real Kestrel server: prompt with open hub clients, and a stop that may run more than once.</summary>
public sealed class ShutdownTests
{
    private static readonly StreamKey LevelA = new("demo.uav-a", "unit-a", "a.level");

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Theory]
    [InlineData("stop")]
    [InlineData("release")]
    [InlineData("dispose")]
    public async Task Shutdown_deadline_bounds_uncooperative_provider(string blockedPhase)
    {
        var clock = new Microsoft.Extensions.Time.Testing.FakeTimeProvider();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var resume = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var provider = new ScriptedProvider(Fixtures.Catalog())
        {
            OnShutdown = phase =>
            {
                if (phase == "release" && blockedPhase == "dispose")
                {
                    throw new IOException("Synthetic release failure");
                }

                if (phase == blockedPhase)
                {
                    entered.SetResult();
                    return resume.Task;
                }

                return Task.CompletedTask;
            },
        };
        await using var factory = new ScriptedGatewayFactory(provider) { Clock = clock };
        await factory.WaitUntilReadyAsync();
        var hosted = factory.Services.GetServices<IHostedService>().OfType<ProviderHostedService>().Single();
        var stop = hosted.StopAsync(Ct);
        try
        {
            await entered.Task.WaitAsync(ProviderGatewayFactory.HangGuard, Ct);
            clock.Advance(TimeSpan.FromSeconds(14));
            Assert.False(stop.IsCompleted);
            clock.Advance(TimeSpan.FromSeconds(1));
            await stop.WaitAsync(TimeSpan.FromSeconds(2), Ct);
            Assert.Equal(RuntimeStatus.Stopped, factory.Runtime.Status.Status);
            Assert.False(factory.Runtime.ProviderReleased);
        }
        finally
        {
            resume.TrySetResult();
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Shutdown_with_an_open_subscribed_hub_client_finishes_promptly(bool automaticReconnect)
    {
        var factory = new ProviderGatewayFactory();
        HubConnection? connection = null;
        try
        {
            factory.UseKestrel(0);
            factory.StartServer();
            await factory.WaitUntilReadyAsync();
            var builder = new HubConnectionBuilder()
                .WithUrl(new Uri(factory.ClientOptions.BaseAddress, HubNames.Route), o => o.Transports = HttpTransportType.WebSockets)
                .AddJsonProtocol(o => MoavJson.Configure(o.PayloadSerializerOptions));
            if (automaticReconnect)
            {
                // Reconnects immediately after the server closes it: the case that used to hold shutdown for 15 s.
                builder.WithAutomaticReconnect();
            }

            connection = builder.Build();
            var batches = 0;
            connection.On<SignalBatch>(HubNames.SignalBatch, _ => Interlocked.Increment(ref batches));
            await connection.StartAsync(Ct);
            var ack = await connection.InvokeAsync<SubscriptionAck>(HubNames.SubscribeSignals,
                new SubscribeSignalsRequest("s", [LevelA], DeliveryMode.EveryObservation), Ct);
            Assert.True(ack.Accepted);
            await Eventually.TrueAsync(() => Volatile.Read(ref batches) > 0, "live batches on the open connection");
            var dispatcher = factory.Dispatcher;
            var live = factory.Runtime.Data!.Live;

            var stopwatch = Stopwatch.StartNew();
            await factory.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(20), Ct);

            Assert.True(stopwatch.Elapsed < TimeSpan.FromSeconds(3), $"Shutdown took {stopwatch.Elapsed}.");
            Assert.Equal(0, dispatcher.ActiveDeliveryLoops);
            Assert.Equal(0, live.SubscriptionCount);
        }
        finally
        {
            if (connection is not null)
            {
                await connection.DisposeAsync();
            }

            await factory.DisposeAsync();
        }
    }

    [Fact]
    public async Task Stop_is_idempotent_and_safe_after_dispose()
    {
        await using var factory = new ProviderGatewayFactory();
        await factory.WaitUntilReadyAsync();
        var capture = new CapturingLoggerProvider();
        factory.Services.GetRequiredService<ILoggerFactory>().AddProvider(capture);
        var hosted = factory.Services.GetServices<IHostedService>().OfType<ProviderHostedService>().Single();

        await Task.WhenAll(hosted.StopAsync(Ct), hosted.StopAsync(Ct));
        await hosted.StopAsync(Ct);
        hosted.Dispose();
        await hosted.StopAsync(Ct);
        hosted.Dispose();

        Assert.Single(capture.Messages, m => m.StartsWith("Ingestion stopped", StringComparison.Ordinal));
        Assert.True(factory.Runtime.ProviderReleased);
    }

    [Fact]
    public async Task Stop_before_start_after_dispose_does_nothing()
    {
        await using var factory = new ProviderGatewayFactory();
        await factory.WaitUntilReadyAsync();
        var services = factory.Services;
        using var hosted = ActivatorUtilities.CreateInstance<ProviderHostedService>(services);

        hosted.Dispose();
        await hosted.StopAsync(Ct);
        await hosted.StopAsync(Ct);
    }

    [Fact]
    public async Task Request_rejection_is_logged_below_error()
    {
        await using var factory = new ProviderGatewayFactory();
        await factory.WaitUntilReadyAsync();
        var capture = new CapturingLoggerProvider();
        factory.Services.GetRequiredService<ILoggerFactory>().AddProvider(capture);
        await using var connection = factory.CreateHubConnection();
        await connection.StartAsync(Ct);
        await Assert.ThrowsAsync<Microsoft.AspNetCore.SignalR.HubException>(() =>
            connection.InvokeAsync<SubscriptionAck>(HubNames.SubscribeSignals, new SubscribeSignalsRequest("empty", []), Ct));

        Assert.DoesNotContain(LogLevel.Error, capture.Rejections);
        Assert.Contains(LogLevel.Information, capture.Rejections);
    }

    private sealed class CapturingLoggerProvider : ILoggerProvider
    {
        public ConcurrentQueue<LogLevel> Rejections { get; } = new();

        public ConcurrentQueue<string> Messages { get; } = new();

        public ILogger CreateLogger(string categoryName) => new Capturing(this, categoryName);

        public void Dispose()
        {
        }

        private sealed class Capturing(CapturingLoggerProvider owner, string category) : ILogger
        {
            public IDisposable? BeginScope<TState>(TState state)
                where TState : notnull => null;

            public bool IsEnabled(LogLevel logLevel) => true;

            public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
            {
                if (exception is Microsoft.AspNetCore.SignalR.HubException)
                {
                    owner.Rejections.Enqueue(logLevel);
                }

                if (category == typeof(ProviderHostedService).FullName)
                {
                    owner.Messages.Enqueue(formatter(state, exception));
                }
            }
        }
    }
}
