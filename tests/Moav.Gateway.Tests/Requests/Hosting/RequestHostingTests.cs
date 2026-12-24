using System.Net;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Time.Testing;
using Moav.Contracts.Errors;
using Moav.Contracts.Requests;
using Moav.Gateway.Runtime;
using Moav.Infrastructure.Sqlite.Requests;
using static Moav.Gateway.Tests.Requests.Hosting.RequestHostFactory;

namespace Moav.Gateway.Tests.Requests.Hosting;

public sealed class RequestHostingTests
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Fact]
    public async Task OperationsCatalogRecordsGeneratedTelemetry()
    {
        using var directory = new LedgerDirectory();
        await using var host = RequestHostFactory.Create(directory, true,
            ("History:Enabled", "true"), ("History:BatchSize", "1"), ("History:Path", directory.LedgerPath + ".history"));
        using var client = await host.StartAsync();
        var data = host.Runtime.Data!;
        await Eventually.TrueAsync(() => data.Live.QueryReport("demo.uav-a", "unit-a", "a.overview") != null
            || data.Processor.Counters.Rejected > 0, "generated telemetry");
        Assert.Equal(0, data.Processor.Counters.Rejected);
        var current = data.Live.QueryReport("demo.uav-a", "unit-a", "a.overview")!;
        await Eventually.TrueAsync(async () =>
        {
            using var response = await client.GetAsync(Route("history/reports/" + current.ObservationRef), Token);
            return response.StatusCode == HttpStatusCode.OK;
        }, "recorded current report");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task UnavailableHistoryDegradesReadinessWhileLiveIngestionContinues(bool ledgerUnavailable)
    {
        using var directory = new LedgerDirectory();
        if (ledgerUnavailable)
        {
            await File.WriteAllBytesAsync(directory.LedgerPath, [.. Enumerable.Repeat((byte)'x', 4096)], Token);
        }

        await using var host = RequestHostFactory.Create(directory, true,
            ("History:Enabled", "true"), ("History:Path", Path.GetDirectoryName(directory.LedgerPath)!));
        using var client = host.CreateClient();
        await Eventually.TrueAsync(() => host.Runtime.Status.Status == RuntimeStatus.Ready
            && host.Runtime.Data!.Live.CommittedSequence > 0, "live ingestion", ProviderGatewayFactory.StartupGuard);
        using var ready = await client.GetAsync(new Uri("/health/ready", UriKind.Relative), Token);
        Assert.Equal(HttpStatusCode.OK, ready.StatusCode);
        var body = System.Text.Json.Nodes.JsonNode.Parse(await ready.Content.ReadAsStringAsync(Token))!;
        Assert.Equal("Degraded", (string?)body["status"]);
        var reason = (string?)body["entries"]!["provider"]!["description"];
        Assert.Contains("History degraded: initialization failed", reason, StringComparison.Ordinal);
        if (ledgerUnavailable)
        {
            Assert.Contains("Request ledger degraded: initialization pending", reason, StringComparison.Ordinal);
        }
        using var live = await client.GetAsync(new Uri("/health/live", UriKind.Relative), Token);
        Assert.Equal(HttpStatusCode.OK, live.StatusCode);
    }

    [Theory]
    [InlineData("a.acknowledge", "succeeded")]
    [InlineData("a.fail", "failed")]
    [InlineData("a.invalid-output", "failed")]
    public async Task ComposedRuntimeExecutesAcceptedWork(string operationId, string status)
    {
        using var directory = new LedgerDirectory();
        await using var host = RequestHostFactory.Create(directory);
        using var client = await host.StartAsync();

        var id = await SubmitAsync(client, Submission("k", operationId));

        await UntilStatusAsync(client, id, status);
        Assert.True(File.Exists(directory.LedgerPath));
    }

    [Fact]
    public async Task ReadOnlyProviderServesTelemetryWithEmptyOperationDiscovery()
    {
        using var directory = new LedgerDirectory();
        await using var host = RequestHostFactory.Create(directory, operations: false);
        using var client = await host.StartAsync();

        Assert.Empty((await GetAsync(client, "operations"))["items"]!.AsArray());
        Assert.NotEmpty((await GetAsync(client, "signals"))["items"]!.AsArray());
        using var submit = await PostAsync(client, Submission("k"));
        await Problems.AssertAsync(submit, HttpStatusCode.NotFound, ErrorCodes.UnknownOperation);
        Assert.Empty((await GetAsync(client, "requests"))["items"]!.AsArray());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task UnavailableLedgerClosesAdmissionAndLeavesTelemetryUsable(bool foreignDatabase)
    {
        using var directory = new LedgerDirectory();
        byte[] content;
        if (foreignDatabase)
        {
            // A history database is valid SQLite but not a request ledger.
            _ = new Moav.Infrastructure.Sqlite.SqliteHistoryStore(directory.LedgerPath);
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            content = await File.ReadAllBytesAsync(directory.LedgerPath, Token);
        }
        else
        {
            content = [.. Enumerable.Repeat((byte)'x', 4096)];
            await File.WriteAllBytesAsync(directory.LedgerPath, content, Token);
        }

        await using var host = RequestHostFactory.Create(directory);
        using var client = await host.StartAsync();

        using var submit = await PostAsync(client, Submission("k"));
        await Problems.AssertAsync(submit, HttpStatusCode.ServiceUnavailable, ErrorCodes.LedgerUnavailable);
        using var list = await client.GetAsync(Route("requests"), Token);
        await Problems.AssertAsync(list, HttpStatusCode.ServiceUnavailable, ErrorCodes.LedgerUnavailable);
        Assert.NotEmpty((await GetAsync(client, "signals"))["items"]!.AsArray());
        using var ready = await client.GetAsync(new Uri("/health/ready", UriKind.Relative), Token);
        Assert.Equal(HttpStatusCode.OK, ready.StatusCode);
        Assert.Contains("Request ledger degraded: initialization pending", await ready.Content.ReadAsStringAsync(Token), StringComparison.Ordinal);
        using var live = await client.GetAsync(new Uri("/health/live", UriKind.Relative), Token);
        Assert.Equal(HttpStatusCode.OK, live.StatusCode);
        Assert.Equal(content, await File.ReadAllBytesAsync(directory.LedgerPath, Token));
    }

    [Fact]
    public async Task NoProviderModeExposesOnlyProbesAndCreatesNoLedger()
    {
        using var directory = new LedgerDirectory();
        await using var host = RequestHostFactory.Create(directory, operations: false, ("Provider:Type", "None"));
        using var client = host.CreateClient();

        foreach (var path in new[] { "/api/v1/requests", "/api/v1/operations" })
        {
            using var response = await client.GetAsync(new Uri(path, UriKind.Relative), Token);
            Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        }

        using var negotiate = await client.PostAsync(
            new Uri("/hubs/v1/communication/negotiate?negotiateVersion=1", UriKind.Relative), null, Token);
        Assert.Equal(HttpStatusCode.NotFound, negotiate.StatusCode);
        using var live = await client.GetAsync(new Uri("/health/live", UriKind.Relative), Token);
        Assert.Equal(HttpStatusCode.OK, live.StatusCode);
        Assert.False(File.Exists(directory.LedgerPath));
    }

    [Fact]
    public async Task ShutdownAccountsForRunningWorkAndTheNextStartResumesQueuedWork()
    {
        using var directory = new LedgerDirectory();
        string running, queued;
        await using (var first = RequestHostFactory.Create(directory))
        {
            using var client = await first.StartAsync();
            running = await SubmitAsync(client, Steps("running", 20, 1000));
            await UntilStatusAsync(client, running, "running");
            queued = await SubmitAsync(client, Steps("queued", 1, 0));
        }

        var ledger = new SqliteRequestLedger(directory.LedgerPath);
        Assert.Equal(RequestStatus.Indeterminate, (await ledger.GetAsync(running, Token))!.Detail.Status);
        Assert.Equal(RequestStatus.Accepted, (await ledger.GetAsync(queued, Token))!.Detail.Status);

        await using var second = RequestHostFactory.Create(directory);
        using var restarted = await second.StartAsync();
        await UntilStatusAsync(restarted, queued, "succeeded");
        await UntilStatusAsync(restarted, running, "indeterminate");
    }

    [Fact]
    public async Task RecoveryNeverReexecutesWorkThatMayHaveRun()
    {
        using var directory = new LedgerDirectory();
        var clock = new FakeTimeProvider(DateTimeOffset.UtcNow);
        var stubborn = new StubbornExecutor();
        string id;
        await using (var first = RequestHostFactory.Create(directory, stubborn, clock))
        {
            using var client = await first.StartAsync();
            id = await SubmitAsync(client, Submission("k"));
            await stubborn.Entered.Task.WaitAsync(ProviderGatewayFactory.HangGuard, Token);

            // The handler ignores cancellation: shutdown gives up on it within the deadline.
            var hosted = first.Services.GetServices<IHostedService>().OfType<ProviderHostedService>().Single();
            var stop = hosted.StopAsync(Token);
            for (var second = 0; second < 20 && !stop.IsCompleted; second++)
            {
                clock.Advance(TimeSpan.FromSeconds(1));
                await Task.WhenAny(stop, Task.Delay(TimeSpan.FromMilliseconds(200), Token));
            }

            await stop.WaitAsync(ProviderGatewayFactory.HangGuard, Token);
            Assert.Equal(RuntimeStatus.Stopped, first.Runtime.Status.Status);
            Assert.True(first.Runtime.ProviderReleased);
        }

        var ledger = new SqliteRequestLedger(directory.LedgerPath);
        Assert.Equal(RequestStatus.Running, (await ledger.GetAsync(id, Token))!.Detail.Status);

        var fresh = new StubbornExecutor();
        await using var next = RequestHostFactory.Create(directory, fresh, clock);
        using var restarted = await next.StartAsync();
        var detail = await UntilStatusAsync(restarted, id, "indeterminate");
        Assert.True((bool)detail["outcome"]!["effectUncertain"]!);
        Assert.Equal(0, fresh.Calls);
        // The abandoned handler reports late: recorded as evidence, never as a new outcome.
        stubborn.Release.SetResult();
        await Eventually.TrueAsync(
            async () => !(await ledger.ReadLateEvidenceAsync(id, Token)).IsEmpty, "late evidence");
        Assert.Equal(RequestStatus.Indeterminate, (await ledger.GetAsync(id, Token))!.Detail.Status);
    }

    [Fact]
    public async Task TerminalRequestsArePurgedAfterTheRetentionPeriod()
    {
        using var directory = new LedgerDirectory();
        var clock = new FakeTimeProvider(DateTimeOffset.UtcNow);
        var executor = new StubbornExecutor();
        executor.Release.SetResult();
        await using var host = RequestHostFactory.Create(directory, executor, clock);
        using var client = await host.StartAsync();
        var id = await SubmitAsync(client, Submission("k"));
        await UntilStatusAsync(client, id, "succeeded");
        var ledger = new SqliteRequestLedger(directory.LedgerPath);

        clock.Advance(TimeSpan.FromHours(25));

        await Eventually.TrueAsync(async () =>
        {
            clock.Advance(TimeSpan.FromMinutes(1));
            return await ledger.GetAsync(id, Token) is null;
        }, "retention");
    }

    [Theory]
    [InlineData("Requests:Workers", "0")]
    [InlineData("Requests:Workers", "many")]
    [InlineData("Requests:Workers", "")]
    [InlineData("Requests:MaximumPending", "0")]
    [InlineData("Requests:MaximumOutputBytes", "1048577")]
    [InlineData("Requests:RetentionHours", "23")]
    [InlineData("Requests:MaintenanceBatchSize", "0")]
    [InlineData("Requests:MaxSubscriptionsPerConnection", "0")]
    [InlineData("Requests:MaxFilterIdsPerConnection", "1001")]
    [InlineData("Requests:NotificationQueueCapacity", "0")]
    [InlineData("Requests:Path", "")]
    [InlineData("Requests:Worker", "4")]
    public async Task ConfigurationValidationNamesTheInvalidOption(string key, string value)
    {
        using var directory = new LedgerDirectory();
        var (code, output) = await ValidateAsync(directory, (key, value));

        Assert.Equal(1, code);
        Assert.Contains(key, output, StringComparison.OrdinalIgnoreCase);
        Assert.False(File.Exists(directory.LedgerPath));
    }

    [Fact]
    public async Task ConfigurationValidationRejectsASharedHistoryAndLedgerFile()
    {
        using var directory = new LedgerDirectory();
        var (code, output) = await ValidateAsync(directory, ("History:Path", directory.LedgerPath), ("History:Enabled", "true"));

        Assert.Equal(1, code);
        Assert.Contains("Requests:Path", output, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ConfigurationValidationStartsNoWorker()
    {
        using var directory = new LedgerDirectory();
        var (code, output) = await ValidateAsync(directory);

        Assert.True(code == 0, output);
        Assert.False(File.Exists(directory.LedgerPath));
    }

    private static async Task<(int Code, string Output)> ValidateAsync(
        LedgerDirectory directory, params (string Key, string Value)[] extra)
    {
        var settings = RequestHostFactory.Settings(directory.LedgerPath, operations: true, extra);
        settings["Provider:Type"] = "SyntheticUavA";
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(settings).Build();
        using var output = new StringWriter();
        var code = await Moav.Gateway.Composition.ConfigValidation.ValidateAsync(configuration, output, cancellationToken: Token);
        return (code, output.ToString());
    }
}
