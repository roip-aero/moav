using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Moav.Contracts.Requests;
using Moav.Gateway.Composition;
using Moav.Provider.Abstractions;

namespace Moav.Gateway.Tests.Requests.Hosting;

/// <summary>A temporary directory that holds a real <c>requests.db</c> across gateway restarts.</summary>
internal sealed class LedgerDirectory : IDisposable
{
    private readonly string root = Directory.CreateTempSubdirectory("moav-request-host-").FullName;

    public string LedgerPath => Path.Combine(root, "requests.db");

    /// <summary>
    /// Deletes the directory. A stopped host holds no handle (<see cref="LedgerReleaseTests"/>); a killed gateway process can
    /// keep one for a moment on Windows, so deletion is retried and a lasting lock still fails the test.
    /// </summary>
    public void Dispose()
    {
        for (var attempt = 1; Directory.Exists(root); attempt++)
        {
            try
            {
                Directory.Delete(root, recursive: true);
                return;
            }
            catch (IOException) when (attempt < 50)
            {
                Thread.Sleep(100);
            }
        }
    }

    /// <summary>Deletes the directory now, with no retry: fails while any handle on a file in it is open.</summary>
    public void DeleteNow() => Directory.Delete(root, recursive: true);

    public bool Exists => Directory.Exists(root);

    public string CatalogWithTelemetry()
    {
        var path = Path.Combine(root, "operations-catalog.json");
        File.Copy(Path.Combine(AppContext.BaseDirectory, "fixtures", "requests", "operations-catalog.json"), path);
        return path;
    }
}

/// <summary>The production composition with the synthetic provider and a temporary ledger.</summary>
internal sealed class RequestHostFactory : ProviderGatewayFactory
{
    private RequestHostFactory(Dictionary<string, string?> settings)
        : base(settings)
    {
    }

    /// <summary>Replaces the provider's operation port.</summary>
    public IOperationExecutor? Executor { get; init; }

    /// <summary>Replaces the clock.</summary>
    public TimeProvider? Clock { get; init; }

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    public static Dictionary<string, string?> Settings(string ledgerPath, bool operations, params (string Key, string Value)[] extra)
    {
        var settings = new Dictionary<string, string?> { ["Requests:Path"] = ledgerPath };
        if (operations)
        {
            settings["Provider:CatalogPath"] = Path.Combine(AppContext.BaseDirectory, "fixtures", "requests", "operations-catalog.json");
        }

        foreach (var (key, value) in extra)
        {
            settings[key] = value;
        }

        return settings;
    }

    public static RequestHostFactory Create(
        LedgerDirectory directory, bool operations = true, params (string Key, string Value)[] extra) =>
        new(Settings(directory.LedgerPath, operations, extra));

    public static RequestHostFactory Create(
        LedgerDirectory directory, IOperationExecutor executor, TimeProvider? clock = null) =>
        // A long production period: advancing a manual clock must not replay thousands of reports.
        new(Settings(directory.LedgerPath, operations: true, ("Provider:IntervalMs", "3600000")))
        {
            Executor = executor,
            Clock = clock,
        };

    public async Task<HttpClient> StartAsync()
    {
        await WaitUntilReadyAsync();
        return CreateClient();
    }

    public static Uri Route(string path) => new("/api/v1/" + path, UriKind.Relative);

    public static JsonObject Submission(
        string key, string operationId = "a.acknowledge", string input = "{}", Action<JsonObject>? change = null)
    {
        var submission = new JsonObject
        {
            ["providerId"] = "demo.uav-a",
            ["operationId"] = operationId,
            ["operationVersion"] = 1,
            ["idempotencyKey"] = key,
            ["input"] = JsonNode.Parse(input),
        };
        change?.Invoke(submission);
        return submission;
    }

    public static JsonObject Steps(string key, int steps, int stepMs, Action<JsonObject>? change = null) =>
        Submission(key, "a.run-steps", $$"""{"steps":{{steps}},"stepMs":{{stepMs}}}""", change);

    public static Task<HttpResponseMessage> PostAsync(HttpClient client, JsonNode body) =>
        client.PostAsync(Route("requests"), new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json"), Token);

    public static async Task<string> SubmitAsync(HttpClient client, JsonNode body)
    {
        using var response = await PostAsync(client, body);
        Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
        return (string)(await response.Content.ReadFromJsonAsync<JsonObject>(Token))!["requestId"]!;
    }

    public static async Task<JsonObject> GetAsync(HttpClient client, string path)
    {
        using var response = await client.GetAsync(Route(path), Token);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return (await response.Content.ReadFromJsonAsync<JsonObject>(Token))!;
    }

    public static async Task<JsonObject> UntilStatusAsync(HttpClient client, string requestId, string status)
    {
        JsonObject detail = [];
        await Eventually.TrueAsync(async () =>
        {
            detail = await GetAsync(client, "requests/" + requestId);
            return (string)detail["status"]! == status;
        }, $"request {requestId} to become {status}");
        return detail;
    }

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        base.ConfigureWebHost(builder);
        builder.ConfigureTestServices(services =>
        {
            if (Clock is { } clock)
            {
                services.AddSingleton(clock);
            }

            if (Executor is { } executor)
            {
                services.AddSingleton<IProviderFactory>(new ExecutorFactory(executor));
            }
        });
    }

    private sealed class ExecutorFactory(IOperationExecutor executor) : IProviderFactory
    {
        public ComposedProvider? Create(ProviderOptions options, TimeProvider time) =>
            ProviderComposition.Create(options, time)! with { Operations = executor };
    }
}

/// <summary>A handler that ignores cancellation until the test releases it.</summary>
internal sealed class StubbornExecutor : IOperationExecutor
{
    private int calls;

    public TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public int Calls => Volatile.Read(ref calls);

    public async Task<OperationResult> ExecuteAsync(
        OperationInvocation invocation, IProgress<RequestProgress> progress, CancellationToken cancellationToken)
    {
        Interlocked.Increment(ref calls);
        Entered.TrySetResult();
        await Release.Task;
        using var output = JsonDocument.Parse("null");
        return OperationResult.Success(output.RootElement);
    }
}
