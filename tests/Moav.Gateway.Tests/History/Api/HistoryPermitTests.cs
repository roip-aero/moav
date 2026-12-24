using System.Net;
using System.Net.Http.Json;
using System.Reflection;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Moav.Application.History.Contracts;
using Moav.Application.History.Models;
using Moav.Infrastructure.Sqlite;

namespace Moav.Gateway.Tests.History.Api;

/// <summary>The 16 query and two export permits, filled repeatedly with controlled blocked readers.</summary>
public sealed class HistoryPermitTests
{
    private static readonly Uri Availability = new("/api/v1/history/availability", UriKind.Relative);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public Task Sixteen_query_permits_survive_rejection_cancellation_success_and_failure() => ProveAsync(
        16, nameof(IHistoryStore.GetCoverageAsync), "HISTORY_QUERY_LIMIT",
        () => new HttpRequestMessage(HttpMethod.Get, Availability));

    [Fact]
    public Task Two_export_permits_survive_rejection_cancellation_success_and_failure() => ProveAsync(
        2, nameof(IHistoryStore.GetRetentionGenerationAsync), "HISTORY_EXPORT_LIMIT",
        () => new HttpRequestMessage(HttpMethod.Post, new Uri("/api/v1/history/export", UriKind.Relative))
        {
            Content = JsonContent.Create(new
            {
                format = "zip",
                streams = new[] { new { providerId = "test.one", entityId = "a", signalId = "test.number" } },
                from = "1970-01-01T00:00:00Z",
                to = "1970-01-01T00:00:08Z"
            })
        });

    private static async Task ProveAsync(int ceiling, string blocked, string code, Func<HttpRequestMessage> request)
    {
        var directory = Directory.CreateTempSubdirectory();
        try
        {
            using var sqlite = new SqliteHistoryStore(Path.Combine(directory.FullName, "permits.sqlite"));
            var store = DispatchProxy.Create<IHistoryStore, GatedStore>();
            var gate = (GatedStore)(object)store;
            gate.Inner = sqlite;
            gate.Blocked = blocked;
            await using var factory = new ScriptedGatewayFactory(new(Fixtures.Catalog()), new() { ["History:Enabled"] = "true" });
            await using var host = factory.WithWebHostBuilder(builder =>
                builder.ConfigureTestServices(services => services.AddSingleton(store)));
            using var client = host.CreateClient();
            await Eventually.TrueAsync(async () =>
            {
                using var ready = await client.GetAsync(new Uri("/health/ready", UriKind.Relative), Ct);
                return ready.IsSuccessStatusCode;
            }, "gateway readiness", ProviderGatewayFactory.StartupGuard);

            async Task<HttpResponseMessage> SendAsync(string application, CancellationToken token)
            {
                using var message = request();
                // A caller-chosen label, never an identity that earns its own quota.
                message.Headers.Add("X-Moav-Application-Id", application);
                return await client.SendAsync(message, token);
            }

            // A permit is returned just after its request ends, so an early 429 is retried. A leak never fills the round.
            async Task<HttpResponseMessage> OccupyAsync(string application, CancellationToken token)
            {
                while (true)
                {
                    var response = await SendAsync(application, token);
                    if (response.StatusCode != HttpStatusCode.TooManyRequests)
                    {
                        return response;
                    }

                    response.Dispose();
                    await Task.Delay(10, token);
                }
            }

            foreach (var release in new[] { "cancel", "succeed", "fail", "succeed" })
            {
                using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(Ct);
                var hold = gate.Arm();
                var held = Enumerable.Range(0, ceiling).Select(i => OccupyAsync($"application-{i}", cancellation.Token)).ToArray();
                await Eventually.TrueAsync(() => gate.Entered == ceiling, $"{ceiling} blocked readers before {release}");

                for (var attempt = 0; attempt < 3; attempt++)
                {
                    using var excess = await SendAsync($"unused-application-{attempt}", Ct);
                    var problem = await Problems.AssertAsync(excess, HttpStatusCode.TooManyRequests, code);
                    Assert.False(string.IsNullOrWhiteSpace(problem.GetProperty("detail").GetString()));
                    Assert.Equal(TimeSpan.FromSeconds(1), excess.Headers.RetryAfter!.Delta);
                }

                if (release == "cancel")
                {
                    await cancellation.CancelAsync();
                    foreach (var pending in held)
                    {
                        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending);
                    }

                    continue;
                }

                if (release == "fail")
                {
                    hold.SetException(new IOException("Synthetic storage failure."));
                }
                else
                {
                    hold.SetResult();
                }

                foreach (var pending in held)
                {
                    using var response = await pending;
                    Assert.Equal(release == "fail" ? HttpStatusCode.ServiceUnavailable : HttpStatusCode.OK, response.StatusCode);
                }
            }
        }
        finally
        {
            directory.Delete(true);
        }
    }

    /// <summary>Forwards to <see cref="Inner"/>, holding every call of one method until the armed gate completes.</summary>
    public class GatedStore : DispatchProxy
    {
        private volatile TaskCompletionSource? hold;
        private int entered;

        internal IHistoryStore Inner { get; set; } = null!;

        internal string Blocked { get; set; } = string.Empty;

        internal int Entered => Volatile.Read(ref entered);

        internal TaskCompletionSource Arm()
        {
            Volatile.Write(ref entered, 0);
            return hold = new(TaskCreationOptions.RunContinuationsAsynchronously);
        }

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
        {
            ArgumentNullException.ThrowIfNull(targetMethod);
            if (targetMethod.Name != Blocked || hold is not { } current)
            {
                return targetMethod.Invoke(Inner, args);
            }

            var token = (CancellationToken)args![^1]!;
            return targetMethod.Name == nameof(IHistoryStore.GetCoverageAsync)
                ? HeldAsync(current, () => Inner.GetCoverageAsync((ReceiptInterval)args[0]!, token), token)
                : HeldAsync(current, () => Inner.GetRetentionGenerationAsync(token), token);
        }

        private async Task<T> HeldAsync<T>(TaskCompletionSource current, Func<Task<T>> call, CancellationToken token)
        {
            Interlocked.Increment(ref entered);
            await current.Task.WaitAsync(token);
            return await call();
        }
    }
}
