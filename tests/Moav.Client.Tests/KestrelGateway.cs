using System.Collections.Concurrent;
using System.Globalization;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.SignalR;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Moav.Contracts.Errors;
using Moav.Contracts.Subscriptions;

namespace Moav.Client.Tests;

/// <summary>
/// The real gateway with synthetic provider A, listening on a dynamic loopback port (Kestrel), so the SDK runs with its own
/// HttpClient and SignalR WebSocket transport. Fixture names are allowed in tests; the SDK only discovers them.
/// </summary>
public sealed class KestrelGateway : WebApplicationFactory<Program>, IAsyncLifetime
{
    /// <summary>Production period of the synthetic provider.</summary>
    public const int IntervalMs = 50;

    /// <summary>Upper bound for any single wait.</summary>
    public static readonly TimeSpan HangGuard = TimeSpan.FromSeconds(10);

    /// <summary>Upper bound for startup, which includes compiling the catalog schemas once per process.</summary>
    private static readonly TimeSpan StartupGuard = TimeSpan.FromSeconds(60);

    // This host's own databases: parallel hosts must not contend for a file.
    private readonly string files = Directory.CreateTempSubdirectory("moav-client-host-").FullName;

    private readonly HubSeams? faults;
    private readonly ConnectionTracker connections = new();

    public KestrelGateway() => UseKestrel(0);

    internal KestrelGateway(HubSeams faults) : this() => this.faults = faults;

    internal string? InvocationLog { get; init; }

    internal ConcurrentQueue<string> Invocations { get; } = new();

    internal bool Operations { get; init; }

    internal string? HistoryPath { get; init; }

    internal int? SubscriptionQueueCapacity { get; init; }

    /// <summary>Root address of the listening gateway, e.g. <c>http://127.0.0.1:54321/</c>.</summary>
    public Uri BaseAddress { get; private set; } = null!;

    /// <summary>Registry counters of the running gateway.</summary>
    public GatewayProbe Probe { get; private set; } = null!;

    public async ValueTask InitializeAsync()
    {
        StartServer();
        var addresses = Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses;
        var address = addresses.First().Replace("[::]", "127.0.0.1", StringComparison.Ordinal).Replace("0.0.0.0", "127.0.0.1", StringComparison.Ordinal);
        BaseAddress = new Uri(address.EndsWith('/') ? address : address + "/");
        Probe = new GatewayProbe(Services);

        // Ready: catalog validated and provider started.
        using var http = new HttpClient { BaseAddress = BaseAddress };
        await Eventually.TrueAsync(
            async () =>
            {
                using var response = await http.GetAsync(new Uri("health/ready", UriKind.Relative), TestContext.Current.CancellationToken);
                return response.IsSuccessStatusCode;
            },
            "gateway readiness",
            StartupGuard);
    }

    protected override void Dispose(bool disposing)
    {
        base.Dispose(disposing);
        // Retried because a stopping host can hold a file for a moment; a leftover temporary directory fails no test.
        for (var attempt = 0; disposing && attempt < 20 && Directory.Exists(files); attempt++)
        {
            try
            {
                Directory.Delete(files, recursive: true);
            }
            catch (IOException)
            {
                // Pooled history connections keep the file open on Windows.
                SqliteConnection.ClearAllPools();
                Thread.Sleep(100);
            }
        }
    }

    /// <summary>Hub connections currently open on the gateway.</summary>
    public int OpenHubConnections => connections.Count;

    /// <summary>Hub connections the gateway has accepted so far (a reconnect counts as a new one).</summary>
    public int HubConnectionsAccepted => connections.Accepted;

    /// <summary>Aborts every hub connection from the server side, as a network failure would; clients reconnect automatically.</summary>
    public void AbortHubConnections() => connections.AbortAll();

    public CommunicationClientOptions Options(Action<CommunicationClientOptions>? configure = null)
    {
        var options = new CommunicationClientOptions { BaseAddress = BaseAddress, ApplicationId = "client-tests" };
        configure?.Invoke(options);
        return options;
    }

    public CommunicationClient CreateSdkClient(Action<CommunicationClientOptions>? configure = null) => new(Options(configure));

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        ArgumentNullException.ThrowIfNull(builder);
        builder.UseSetting("OTEL_EXPORTER_OTLP_ENDPOINT", string.Empty);
        builder.UseEnvironment("Production");
        builder.ConfigureAppConfiguration((_, configuration) => configuration.AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Requests:Path"] = Path.Combine(files, "requests.db"),
            ["History:Path"] = Path.Combine(files, "history.sqlite"),
        }));
        if (Operations)
        {
            builder.ConfigureAppConfiguration((_, configuration) => configuration.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Provider:CatalogPath"] = Path.Combine(AppContext.BaseDirectory, "Fixtures", "operations-catalog.json"),
            }));
        }
        if (HistoryPath != null)
        {
            builder.ConfigureAppConfiguration((_, configuration) => configuration.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["History"] = null,
                ["History:Enabled"] = "true",
                ["History:Path"] = HistoryPath,
                ["History:BatchSize"] = "1"
            }));
        }
        if (SubscriptionQueueCapacity is { } capacity)
        {
            builder.UseSetting("Ingestion:SubscriptionQueueCapacity", capacity.ToString(CultureInfo.InvariantCulture));
        }

        builder.ConfigureAppConfiguration((_, configuration) => configuration.AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Provider:Type"] = "SyntheticUavA",
            ["Provider:IntervalMs"] = IntervalMs.ToString(CultureInfo.InvariantCulture),
            ["Provider:Seed"] = "7",
        }));
        builder.ConfigureServices(services =>
        {
            services.TryAddSingleton(TimeProvider.System);
            if (Operations)
            {
                Gateway.Tests.Requests.Subscriptions.InvocationProbe.Install(services, id =>
                {
                    Invocations.Enqueue(id);
                    if (InvocationLog != null)
                    {
                        File.AppendAllText(InvocationLog, id + Environment.NewLine);
                    }
                });
            }
            services.Configure<HubOptions>(hub =>
            {
                hub.AddFilter(connections);
                if (faults is not null)
                {
                    hub.AddFilter(faults);
                }
            });
        });
    }
}

/// <summary>Test-only hub filter that tracks connections so a test can abort them from the server side.</summary>
internal sealed class ConnectionTracker : IHubFilter
{
    private readonly ConcurrentDictionary<string, HubCallerContext> contexts = new(StringComparer.Ordinal);

    private int accepted;

    public int Count => contexts.Count;

    public int Accepted => Volatile.Read(ref accepted);

    public Task OnConnectedAsync(HubLifetimeContext context, Func<HubLifetimeContext, Task> next)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(next);
        contexts[context.Context.ConnectionId] = context.Context;
        Interlocked.Increment(ref accepted);
        return next(context);
    }

    public Task OnDisconnectedAsync(HubLifetimeContext context, Exception? exception, Func<HubLifetimeContext, Exception?, Task> next)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(next);
        contexts.TryRemove(context.Context.ConnectionId, out _);
        return next(context, exception);
    }

    public void AbortAll()
    {
        // Abort the TCP connection under the hub connection (a network failure, so the client reconnects); a hub-level
        // Abort closes gracefully and the client would not reconnect.
        foreach (var context in contexts.Values)
        {
            if (context.GetHttpContext() is { } http)
            {
                http.Abort();
            }
            else
            {
                context.Abort();
            }
        }
    }
}

/// <summary>One accepted health registration, with the means to send it further events.</summary>
internal sealed record HealthRegistration(IClientProxy Caller, SubscriptionAck Ack)
{
    public Task SendAsync(Moav.Contracts.System.SystemHealth health, CancellationToken token) =>
        Caller.SendAsync(HubNames.HealthChanged, new HealthChanged(Ack.GatewaySessionId, Ack.Generation, Ack.SubscriptionId, health), token);
}

/// <summary>Fault injection for negative tests only.</summary>
internal sealed class HubSeams : IHubFilter
{
    private int unsubscribeFailures;

    public IClientProxy? Caller { get; private set; }

    public Moav.Contracts.Requests.RequestSubscriptionAck? RequestAck { get; private set; }

    public SubscriptionAck? Accepted { get; private set; }

    public bool HoldSnapshot { get; set; }

    /// <summary>Accepted health registrations, in registration order.</summary>
    public ConcurrentQueue<HealthRegistration> HealthRegistrations { get; } = new();

    /// <summary>Accepts health subscriptions without registering them, so no health event follows.</summary>
    public bool SilenceHealth { get; set; }

    /// <summary>Runs after the gateway registered a health subscription, before its invocation completes.</summary>
    public Func<Task>? AfterHealthRegistration { get; set; }

    public Func<SubscriptionAck, SubscriptionAck>? RewriteHealthAck { get; set; }

    private int unsubscribeInvocations;

    /// <summary>Rewrites the subscribe invocation result (after the event was sent from the original); null leaves it.</summary>
    public Func<SubscriptionAck, SubscriptionAck>? RewriteSubscribeResult { get; set; }

    /// <summary>Unsubscribe invocations seen, including failed ones.</summary>
    public int UnsubscribeInvocations => Volatile.Read(ref unsubscribeInvocations);

    /// <summary>Fails the next <paramref name="count"/> Unsubscribe invocations before they reach the gateway.</summary>
    public void FailNextUnsubscribe(int count) => Volatile.Write(ref unsubscribeFailures, count);

    public async ValueTask<object?> InvokeMethodAsync(HubInvocationContext invocationContext, Func<HubInvocationContext, ValueTask<object?>> next)
    {
        ArgumentNullException.ThrowIfNull(invocationContext);
        ArgumentNullException.ThrowIfNull(next);
        if (invocationContext.HubMethodName == HubNames.Unsubscribe)
        {
            Interlocked.Increment(ref unsubscribeInvocations);
            if (Interlocked.Decrement(ref unsubscribeFailures) >= 0)
            {
                throw new HubException($"{ErrorCodes.InternalError}: simulated unsubscribe failure");
            }
        }

        if (HoldSnapshot && invocationContext.HubMethodName == HubNames.SubscribeSignals
            && invocationContext.HubMethodArguments[0] is SubscribeSignalsRequest request)
        {
            var pending = new SubscriptionAck("synthetic", 1, request.SubscriptionId, 1, true,
                new EffectiveDelivery(DeliveryMode.EveryObservation, null, QualityPolicy.AllObservations, true), []);
            await invocationContext.Hub.Clients.Caller.SendAsync(HubNames.SubscriptionAck, pending, invocationContext.Context.ConnectionAborted);
            return pending;
        }

        if (SilenceHealth && invocationContext.HubMethodName == HubNames.SubscribeHealth
            && invocationContext.HubMethodArguments[0] is SubscribeHealthRequest silent)
        {
            return HealthRegistrations.Last().Ack with { SubscriptionId = silent.SubscriptionId };
        }

        var result = await next(invocationContext);
        if (invocationContext.HubMethodName == HubNames.SubscribeHealth && result is SubscriptionAck health)
        {
            HealthRegistrations.Enqueue(new(invocationContext.Hub.Clients.Caller, health));
            if (AfterHealthRegistration is { } after)
            {
                await after();
            }

            return RewriteHealthAck?.Invoke(health) ?? health;
        }

        if (invocationContext.HubMethodName == HubNames.SubscribeSignals && result is SubscriptionAck { Accepted: true } ack)
        {
            Caller = invocationContext.Hub.Clients.Caller;
            Accepted = ack;
            return RewriteSubscribeResult?.Invoke(ack) ?? ack;
        }

        if (result is Moav.Contracts.Requests.RequestSubscriptionAck requestAck)
        {
            Caller = invocationContext.Hub.Clients.Caller;
            RequestAck = requestAck;
        }
        return result;
    }
}
