using System.Net;
using System.Net.Http.Json;
using Microsoft.AspNetCore.Http.Connections;
using Microsoft.AspNetCore.SignalR;
using Microsoft.AspNetCore.SignalR.Client;
using Moav.Contracts.Errors;
using Moav.Contracts.History;
using Moav.Contracts.Identity;
using Moav.Contracts.Observations;
using Moav.Contracts.Subscriptions;
using Moav.Provider.Abstractions;

namespace Moav.Gateway.Tests;

/// <summary>Per-connection selection ceilings and the connection ceiling (operations.md "Resource ceilings").</summary>
public sealed class ResourceCeilingTests
{
    private const string ProviderA = "demo.uav-a";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static ProviderCatalog ManyEntities(int count)
    {
        var catalog = Fixtures.Catalog();
        var template = catalog.Entities[0];
        return catalog with { Entities = [.. Enumerable.Range(0, count).Select(i => template with { Id = $"unit-{i}" })] };
    }

    private static StreamKey[] Signals(int count, int entities = 501)
    {
        var ids = Fixtures.Catalog().Signals.Select(signal => signal.Id).ToArray();
        return [.. Enumerable.Range(0, count).Select(i => new StreamKey(ProviderA, $"unit-{i % entities}", ids[i / entities]))];
    }

    private static ReportKey[] Reports(int count, int from = 0) =>
        [.. Enumerable.Range(from, count).Select(i => new ReportKey(ProviderA, $"unit-{i}", "a.overview"))];

    [Theory]
    [InlineData(500, null)]
    [InlineData(2000, "2000")]
    public async Task One_request_is_accepted_at_the_signal_ceiling_and_refused_one_above(int limit, string? configured)
    {
        // 501 entities are needed to select 2001 streams; raise the catalog's entity ceiling so only the signal ceiling is under test.
        var settings = new Dictionary<string, string?> { ["Gateway:MaxEntities"] = "501" };
        if (configured is not null)
        {
            settings["Ingestion:MaxSignalStreamsPerSubscription"] = configured;
        }

        await using var factory = new ScriptedGatewayFactory(new(ManyEntities(501)), settings);
        await factory.WaitUntilReadyAsync();
        await using var connection = factory.CreateHubConnection();
        await connection.StartAsync(Ct);

        var excess = await Assert.ThrowsAsync<HubException>(() => connection.InvokeAsync<SubscriptionAck>(
            HubNames.SubscribeSignals, new SubscribeSignalsRequest("over", Signals(limit + 1), IncludeSnapshot: false), Ct));
        Assert.Contains(ErrorCodes.LimitExceeded, excess.Message, StringComparison.Ordinal);
        Assert.Equal(0, factory.Runtime.Data!.Live.SubscriptionCount);

        var ack = await connection.InvokeAsync<SubscriptionAck>(
            HubNames.SubscribeSignals, new SubscribeSignalsRequest("full", Signals(limit), IncludeSnapshot: false), Ct);
        Assert.True(ack.Accepted);
        Assert.Equal(limit, factory.Runtime.Data.Live.InterestedStreamCount);

        await connection.StopAsync(Ct);
        await Eventually.TrueAsync(() => factory.Runtime.Data.Live.InterestedStreamCount == 0, "interest released on disconnect");
    }

    [Fact]
    public async Task Reports_are_accepted_at_fifty_and_refused_at_fifty_one_by_hub_and_REST()
    {
        await using var factory = new ScriptedGatewayFactory(new(ManyEntities(51)));
        await factory.WaitUntilReadyAsync();
        await using var connection = factory.CreateHubConnection();
        await connection.StartAsync(Ct);

        var excess = await Assert.ThrowsAsync<HubException>(() => connection.InvokeAsync<ReportSubscriptionAck>(
            HubNames.SubscribeReports, new SubscribeReportsRequest("over", Reports(51), IncludeSnapshot: false), Ct));
        Assert.Contains(ErrorCodes.LimitExceeded, excess.Message, StringComparison.Ordinal);
        var ack = await connection.InvokeAsync<ReportSubscriptionAck>(
            HubNames.SubscribeReports, new SubscribeReportsRequest("full", Reports(50), IncludeSnapshot: false), Ct);
        Assert.True(ack.Accepted);
        Assert.Equal(50, factory.Runtime.Data!.Live.InterestedStreamCount);

        using var client = factory.CreateClient();
        var route = new Uri("/api/v1/current/reports/query", UriKind.Relative);
        using var full = await client.PostAsJsonAsync(route, new CurrentReportsQuery(Reports(50)), Ct);
        Assert.Equal(HttpStatusCode.OK, full.StatusCode);
        using var over = await client.PostAsJsonAsync(route, new CurrentReportsQuery(Reports(51)), Ct);
        await Problems.AssertAsync(over, HttpStatusCode.BadRequest, ErrorCodes.LimitExceeded);
    }

    [Fact]
    public async Task Replacement_is_charged_once_and_a_refused_one_keeps_the_old_revision()
    {
        await using var factory = new ScriptedGatewayFactory(new(ManyEntities(8)), new()
        {
            ["Ingestion:MaxSignalStreamsPerSubscription"] = "4",
            ["Ingestion:MaxReportStreamsPerSubscription"] = "4",
        });
        await factory.WaitUntilReadyAsync();
        await using var connection = factory.CreateHubConnection();
        await connection.StartAsync(Ct);
        var live = factory.Runtime.Data!.Live;

        Task<SubscriptionAck> SignalsAsync(string method, object request) => connection.InvokeAsync<SubscriptionAck>(method, request, Ct);
        Task<ReportSubscriptionAck> ReportsAsync(string method, object request) => connection.InvokeAsync<ReportSubscriptionAck>(method, request, Ct);
        StreamKey[] Range(int from, int count) => [.. Signals(from + count, 8).Skip(from)];

        await SignalsAsync(HubNames.SubscribeSignals, new SubscribeSignalsRequest("one", Range(0, 2), IncludeSnapshot: false));
        await SignalsAsync(HubNames.SubscribeSignals, new SubscribeSignalsRequest("two", Range(2, 2), IncludeSnapshot: false));
        var over = await Assert.ThrowsAsync<HubException>(() => SignalsAsync(HubNames.UpdateSignalSubscription,
            new UpdateSignalSubscriptionRequest("one", Range(4, 3), IncludeSnapshot: false)));
        Assert.Contains(ErrorCodes.LimitExceeded, over.Message, StringComparison.Ordinal);
        var invalid = await SignalsAsync(HubNames.UpdateSignalSubscription,
            new UpdateSignalSubscriptionRequest("one", [new(ProviderA, "unit-0", "a.unknown")], IncludeSnapshot: false));
        Assert.False(invalid.Accepted);
        Assert.Equal(4, live.InterestedStreamCount);

        // Same size, different streams: the replaced selection is not charged a second time.
        var replaced = await SignalsAsync(HubNames.UpdateSignalSubscription,
            new UpdateSignalSubscriptionRequest("one", Range(4, 2), IncludeSnapshot: false));
        Assert.Equal(2, replaced.Revision);
        Assert.Equal(4, live.InterestedStreamCount);

        await ReportsAsync(HubNames.SubscribeReports, new SubscribeReportsRequest("three", Reports(2), IncludeSnapshot: false));
        await ReportsAsync(HubNames.SubscribeReports, new SubscribeReportsRequest("four", Reports(2, 2), IncludeSnapshot: false));
        over = await Assert.ThrowsAsync<HubException>(() => ReportsAsync(HubNames.UpdateReportSubscription,
            new UpdateReportSubscriptionRequest("three", Reports(3, 4), IncludeSnapshot: false)));
        Assert.Contains(ErrorCodes.LimitExceeded, over.Message, StringComparison.Ordinal);
        var reports = await ReportsAsync(HubNames.UpdateReportSubscription,
            new UpdateReportSubscriptionRequest("three", Reports(2, 4), IncludeSnapshot: false));
        Assert.Equal(2, reports.Revision);
        Assert.Equal(8, live.InterestedStreamCount);
    }

    [Fact]
    public async Task Concurrent_requests_cannot_overrun_a_small_selection_ceiling()
    {
        const int Attempts = 16;
        await using var factory = new ScriptedGatewayFactory(new(ManyEntities(Attempts)), new()
        {
            ["Ingestion:MaxSignalStreamsPerSubscription"] = "3",
        });
        await factory.WaitUntilReadyAsync();
        var dispatcher = factory.Dispatcher;
        dispatcher.Connect("racer", () => { });
        var arrived = 0;
        var all = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        dispatcher.AdmissionHookForTests = () =>
        {
            if (Interlocked.Increment(ref arrived) == Attempts)
            {
                all.SetResult();
            }

            return all.Task;
        };
        var client = new SilentClient();
        var keys = Signals(Attempts, Attempts);

        var outcomes = await Task.WhenAll(keys.Select(async (key, i) =>
        {
            try
            {
                return (await dispatcher.SubscribeAsync("racer", new($"s{i}", [key], IncludeSnapshot: false), client, Ct)).Accepted;
            }
            catch (HubException error) when (error.Message.StartsWith(ErrorCodes.LimitExceeded, StringComparison.Ordinal))
            {
                return false;
            }
        }));

        Assert.Equal(3, outcomes.Count(accepted => accepted));
        Assert.Equal(3, factory.Runtime.Data!.Live.SubscriptionCount);
        await dispatcher.DisconnectAsync("racer");
        Assert.Equal(0, factory.Runtime.Data.Live.SubscriptionCount);
    }

    [Fact]
    public async Task Concurrent_connections_cannot_overrun_a_small_connection_ceiling()
    {
        await using var factory = new ScriptedGatewayFactory(new(Fixtures.Catalog()), new() { ["Ingestion:MaxConnections"] = "3" });
        await factory.WaitUntilReadyAsync();
        var dispatcher = factory.Dispatcher;
        var refused = new System.Collections.Concurrent.ConcurrentDictionary<string, bool>();
        var ids = Enumerable.Range(0, 32).Select(i => $"racer-{i}").ToArray();

        Parallel.ForEach(ids, id =>
        {
            if (dispatcher.Connect(id, () => Assert.Fail("A refused connection is closed by the hub, not aborted.")) is null)
            {
                refused[id] = true;
            }
        });

        Assert.Equal(3, dispatcher.ConnectionCount);
        Assert.Equal(ids.Length - 3, refused.Count);
        await dispatcher.DisconnectAsync(ids.First(id => !refused.ContainsKey(id)));
        Assert.NotNull(dispatcher.Connect("next", () => { }));
        Assert.Equal(3, dispatcher.ConnectionCount);
    }

    [Fact]
    public async Task The_thirty_first_connection_is_refused_at_negotiation_with_an_actionable_problem()
    {
        await using var factory = new ScriptedGatewayFactory(new(Fixtures.Catalog()));
        await factory.WaitUntilReadyAsync();
        var connections = new List<HubConnection>();
        try
        {
            for (var i = 0; i < 30; i++)
            {
                connections.Add(Negotiating(factory));
                await connections[^1].StartAsync(Ct);
            }

            await Eventually.TrueAsync(() => factory.Dispatcher.ConnectionCount == 30, "thirty registered connections");
            using var client = factory.CreateClient();
            var negotiate = new Uri(HubNames.Route + "/negotiate?negotiateVersion=1", UriKind.Relative);
            using (var refused = await client.PostAsync(negotiate, null, Ct))
            {
                await Problems.AssertAsync(refused, HttpStatusCode.TooManyRequests, ErrorCodes.ConnectionLimitExceeded);
            }

            await using var excess = Negotiating(factory);
            var error = await Assert.ThrowsAsync<HttpRequestException>(() => excess.StartAsync(Ct));
            Assert.Equal(HttpStatusCode.TooManyRequests, error.StatusCode);

            await connections[0].StopAsync(Ct);
            await Eventually.TrueAsync(() => factory.Dispatcher.ConnectionCount == 29, "slot released on disconnect");
            await excess.StartAsync(Ct);
            await Eventually.TrueAsync(() => factory.Dispatcher.ConnectionCount == 30, "freed slot reused");
        }
        finally
        {
            foreach (var connection in connections)
            {
                await connection.DisposeAsync();
            }
        }
    }

    [Fact]
    public async Task A_connection_that_skips_the_negotiation_check_is_closed_with_the_limit_code()
    {
        await using var factory = new ScriptedGatewayFactory(new(Fixtures.Catalog()), new() { ["Ingestion:MaxConnections"] = "1" });
        await factory.WaitUntilReadyAsync();
        await using var connection = factory.CreateHubConnection();
        var closed = new TaskCompletionSource<Exception?>(TaskCreationOptions.RunContinuationsAsynchronously);
        connection.Closed += error =>
        {
            closed.TrySetResult(error);
            return Task.CompletedTask;
        };
        Assert.NotNull(factory.Dispatcher.Connect("holder", () => { }));

        await connection.StartAsync(Ct);

        var error = await closed.Task.WaitAsync(TimeSpan.FromSeconds(10), Ct);
        Assert.Contains(ErrorCodes.ConnectionLimitExceeded, error!.Message, StringComparison.Ordinal);
        Assert.Equal(1, factory.Dispatcher.ConnectionCount);
    }

    private static HubConnection Negotiating(ScriptedGatewayFactory factory)
    {
        var server = factory.Server;
        return new HubConnectionBuilder()
            .WithUrl(new Uri(server.BaseAddress, HubNames.Route), options =>
            {
                options.Transports = HttpTransportType.LongPolling;
                options.HttpMessageHandlerFactory = _ => server.CreateHandler();
            })
            .Build();
    }

    private sealed class SilentClient : IClientProxy
    {
        public Task SendCoreAsync(string method, object?[] args, CancellationToken cancellationToken = default) => Task.CompletedTask;
    }
}
