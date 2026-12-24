using System.Collections.Concurrent;
using System.Globalization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.SignalR;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Moav.Contracts.Subscriptions;

namespace Moav.Examples.Bff.Tests.Hosting;

/// <summary>What one or more gateway runtimes saw from their clients.</summary>
public sealed class GatewayObservations : IHubFilter
{
    private readonly ConcurrentDictionary<(string Connection, string Subscription), bool> registrations = new();
    private readonly ConcurrentDictionary<string, bool> connections = new();
    private int subscribes;

    /// <summary>Signal subscriptions registered and not yet released.</summary>
    public int Registrations => registrations.Count;

    /// <summary>Subscribe invocations so far.</summary>
    public int Subscribes => Volatile.Read(ref subscribes);

    public int Connections => connections.Count;

    public ConcurrentQueue<string> CurrentQueryTraceParents { get; } = new();

    public Task OnConnectedAsync(HubLifetimeContext context, Func<HubLifetimeContext, Task> next)
    {
        connections[context.Context.ConnectionId] = true;
        return next(context);
    }

    public Task OnDisconnectedAsync(HubLifetimeContext context, Exception? exception, Func<HubLifetimeContext, Exception?, Task> next)
    {
        connections.TryRemove(context.Context.ConnectionId, out _);
        foreach (var key in registrations.Keys.Where(key => key.Connection == context.Context.ConnectionId))
        {
            registrations.TryRemove(key, out _);
        }

        return next(context, exception);
    }

    public async ValueTask<object?> InvokeMethodAsync(HubInvocationContext invocationContext, Func<HubInvocationContext, ValueTask<object?>> next)
    {
        var result = await next(invocationContext);
        var connection = invocationContext.Context.ConnectionId;
        if (invocationContext.HubMethodName == HubNames.SubscribeSignals && invocationContext.HubMethodArguments[0] is SubscribeSignalsRequest request)
        {
            Interlocked.Increment(ref subscribes);
            registrations[(connection, request.SubscriptionId)] = true;
        }
        else if (invocationContext.HubMethodName == HubNames.Unsubscribe)
        {
            var argument = invocationContext.HubMethodArguments[0];
            var id = argument as string ?? (string)argument!.GetType().GetProperty("SubscriptionId")!.GetValue(argument)!;
            registrations.TryRemove((connection, id), out _);
        }

        return result;
    }
}

/// <summary>The real gateway with synthetic provider A and recorded history on a loopback port.</summary>
public sealed class TestGateway : WebApplicationFactory<global::Program>
{
    private readonly string historyPath;
    private readonly GatewayObservations observations;

    private TestGateway(string historyPath, GatewayObservations observations, int port)
    {
        this.historyPath = historyPath;
        this.observations = observations;
        UseKestrel(port);
    }

    public Uri BaseAddress { get; private set; } = null!;

    public static async Task<TestGateway> StartAsync(string historyPath, GatewayObservations observations, int port = 0)
    {
        var gateway = new TestGateway(historyPath, observations, port);
        gateway.StartServer();
        var address = gateway.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.First();
        gateway.BaseAddress = new Uri(address.Replace("[::]", "127.0.0.1", StringComparison.Ordinal).TrimEnd('/') + "/");
        using var http = new HttpClient { BaseAddress = gateway.BaseAddress };
        await Poll.UntilAsync(
            async () => (await http.GetAsync(new Uri("health/ready", UriKind.Relative), TestContext.Current.CancellationToken)).IsSuccessStatusCode,
            "gateway readiness");
        return gateway;
    }

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        ArgumentNullException.ThrowIfNull(builder);
        builder.UseSetting("OTEL_EXPORTER_OTLP_ENDPOINT", string.Empty);
        builder.UseEnvironment("Production");
        builder.ConfigureAppConfiguration((_, configuration) => configuration.AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Provider:Type"] = "SyntheticUavA",
            ["Provider:IntervalMs"] = 100.ToString(CultureInfo.InvariantCulture),
            ["Provider:Seed"] = "7",
            ["History:Enabled"] = "true",
            ["History:Path"] = historyPath,
            ["Requests:Path"] = historyPath + ".requests.db",
        }));
        builder.ConfigureServices(services =>
        {
            services.AddSingleton(TimeProvider.System);
            services.Configure<HubOptions>(hub => hub.AddFilter(observations));
            services.AddSingleton<IStartupFilter>(new TraceCapture(observations));
        });
    }

    private sealed class TraceCapture(GatewayObservations observations) : IStartupFilter
    {
        public Action<IApplicationBuilder> Configure(Action<IApplicationBuilder> next) => app =>
        {
            app.Use((context, following) =>
            {
                if (context.Request.Path.Value!.EndsWith("/current/signals/query", StringComparison.Ordinal))
                {
                    observations.CurrentQueryTraceParents.Enqueue(context.Request.Headers.TraceParent.ToString());
                }

                return following(context);
            });
            next(app);
        };
    }
}

internal static class Poll
{
    private static readonly TimeSpan Limit = TimeSpan.FromSeconds(60);

    public static async Task UntilAsync(Func<Task<bool>> condition, string what)
    {
        var started = TimeProvider.System.GetTimestamp();
        while (!await condition())
        {
            Assert.True(TimeProvider.System.GetElapsedTime(started) < Limit, $"Timed out waiting for {what}.");
            await Task.Delay(50, TestContext.Current.CancellationToken);
        }
    }

    public static Task UntilAsync(Func<bool> condition, string what) => UntilAsync(() => Task.FromResult(condition()), what);
}
