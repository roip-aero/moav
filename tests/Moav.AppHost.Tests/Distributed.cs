using System.Collections.Concurrent;
using System.Net.Http.Json;
using System.Text.Json;
using Aspire.Hosting;
using Aspire.Hosting.ApplicationModel;
using Aspire.Hosting.Testing;
using Microsoft.Extensions.DependencyInjection;

namespace Moav.AppHost.Tests;

/// <summary>Bounded, condition-based waiting. Nothing in these tests waits a fixed time for something to happen.</summary>
internal static class Poll
{
    public static readonly TimeSpan Limit = TimeSpan.FromSeconds(90);

    public static async Task<T> UntilAsync<T>(Func<CancellationToken, Task<T?>> probe, string what)
        where T : class
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        deadline.CancelAfter(Limit);
        try
        {
            while (true)
            {
                if (await probe(deadline.Token) is { } result)
                {
                    return result;
                }

                // Only the pause between two probes of the condition.
                await Task.Delay(50, deadline.Token);
            }
        }
        catch (OperationCanceledException) when (!TestContext.Current.CancellationToken.IsCancellationRequested)
        {
            throw new TimeoutException($"Timed out waiting for {what}.");
        }
    }

    public static Task UntilAsync(Func<CancellationToken, Task<bool>> condition, string what) =>
        UntilAsync<object>(async token => await condition(token) ? condition : null, what);
}

/// <summary>Everything one started resource wrote to its console.</summary>
internal sealed class ResourceLogs : IAsyncDisposable
{
    private readonly CancellationTokenSource stop = new();
    private readonly Task reading;

    public ResourceLogs(DistributedApplication app, string resource)
    {
        var service = app.Services.GetRequiredService<ResourceLoggerService>();
        var model = app.Services.GetRequiredService<DistributedApplicationModel>();
        var target = model.Resources.Single(r => r.Name == resource);
        reading = Task.Run(async () =>
        {
            await foreach (var batch in service.WatchAsync(target).WithCancellation(stop.Token))
            {
                foreach (var line in batch)
                {
                    Lines.Enqueue(line.Content);
                }
            }
        });
    }

    public ConcurrentQueue<string> Lines { get; } = new();

    public async ValueTask DisposeAsync()
    {
        await stop.CancelAsync();
        await reading.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        stop.Dispose();
    }
}

internal static class Http
{
    /// <summary>A client that adds no trace context of its own, so a test controls the header.</summary>
    public static HttpClient For(DistributedApplication app, string resource) =>
        new(new SocketsHttpHandler { ActivityHeadersPropagator = null })
        {
            BaseAddress = app.GetEndpoint(resource, "http"),
            Timeout = TimeSpan.FromSeconds(30),
        };

    /// <summary>The JSON body of a successful response; null while the answer is anything else.</summary>
    public static async Task<JsonElement?> TryGetAsync(HttpClient http, string path, CancellationToken cancellationToken)
    {
        try
        {
            using var response = await http.GetAsync(new Uri(path, UriKind.Relative), cancellationToken);
            return response.IsSuccessStatusCode ? await response.Content.ReadFromJsonAsync<JsonElement>(cancellationToken) : null;
        }
        catch (HttpRequestException)
        {
            return null;
        }
    }
}
