using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;
using Moav.Application.Catalog;
using Moav.Application.Requests.Abstractions;
using Moav.Application.Requests.Admission;
using Moav.Application.Requests.Execution;
using Moav.Contracts.Requests;
using Moav.Gateway.Api;
using Moav.Gateway.Runtime;
using Moav.Infrastructure.Sqlite.Requests;

namespace Moav.Gateway.Tests.Requests.Api;

/// <summary>
/// The gateway with the synthetic operation catalog and request services supplied by the test. Nothing dispatches work:
/// tests move requests through the ledger themselves. With <c>ledgerAvailable: false</c> the host keeps the production
/// request services and their <c>Requests:Path</c> names a file that is not a database.
/// </summary>
internal sealed class RequestGatewayFactory : ProviderGatewayFactory, IRequestNotifications
{
    public const string Adapter = "synthetic-requests";

    /// <summary>Content of the unusable ledger file.</summary>
    public const string ForeignContent = "synthetic file that is not a request ledger";

    private readonly string directory;
    private readonly int maximumPending;
    private readonly bool ledgerAvailable;

    public RequestGatewayFactory(int maximumPending = 100, bool ledgerAvailable = true)
        : base(new()
        {
            ["Provider:CatalogPath"] = Path.Combine(AppContext.BaseDirectory, "fixtures", "requests", "operations-catalog.json"),
            ["Provider:InstanceId"] = Adapter,
        })
    {
        this.maximumPending = maximumPending;
        this.ledgerAvailable = ledgerAvailable;
        directory = Directory.CreateTempSubdirectory("moav-request-api-").FullName;
        LedgerPath = Path.Combine(directory, "requests.db");
        Ledger = new SqliteRequestLedger(LedgerPath);
        // Never the test's ledger: the production dispatcher must not pick up the requests a test moves by hand.
        RuntimeLedgerPath = Path.Combine(directory, "runtime-requests.db");
        if (!ledgerAvailable)
        {
            File.WriteAllText(RuntimeLedgerPath, ForeignContent);
        }
    }

    public FakeTimeProvider Time { get; } = new(new DateTimeOffset(2030, 1, 1, 0, 0, 0, TimeSpan.Zero));

    public string LedgerPath { get; }

    public SqliteRequestLedger Ledger { get; }

    /// <summary>The <c>Requests:Path</c> of the production composition.</summary>
    public string RuntimeLedgerPath { get; }

    public bool ProviderAvailable { get; set; } = true;

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    public void Committed(StoredRequest request, RequestEvent committed)
    {
    }

    public async Task<HttpClient> StartAsync()
    {
        await WaitUntilReadyAsync();
        return CreateClient();
    }

    public static JsonObject Submission(string key = "k", string operationId = "a.generate-sample", Action<JsonObject>? change = null)
    {
        var submission = new JsonObject
        {
            ["providerId"] = "demo.uav-a",
            ["operationId"] = operationId,
            ["operationVersion"] = 1,
            ["idempotencyKey"] = key,
            ["input"] = JsonNode.Parse(operationId switch
            {
                "a.generate-sample" => """{"count":2}""",
                "a.run-steps" => """{"steps":2,"stepMs":0}""",
                _ => "{}",
            }),
        };
        if (operationId == "a.generate-sample")
        {
            submission["entityId"] = "unit-a";
        }

        change?.Invoke(submission);
        return submission;
    }

    public static Task<HttpResponseMessage> PostAsync(HttpClient client, string body) =>
        client.PostAsync(Route("requests"), new StringContent(body, Encoding.UTF8, "application/json"), Token);

    public static Task<HttpResponseMessage> PostAsync(HttpClient client, JsonNode body) => PostAsync(client, body.ToJsonString());

    public static async Task<string> SubmitAsync(HttpClient client, JsonNode body)
    {
        using var response = await PostAsync(client, body);
        Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
        return (string)(await response.Content.ReadFromJsonAsync<JsonObject>(Token))!["requestId"]!;
    }

    public static Uri Route(string path) => new("/api/v1/" + path, UriKind.Relative);

    public static async Task<JsonObject> GetAsync(HttpClient client, string path)
    {
        using var response = await client.GetAsync(Route(path), Token);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return (await response.Content.ReadFromJsonAsync<JsonObject>(Token))!;
    }

    /// <summary>Applies the next transition of a request, as execution would.</summary>
    public async Task MoveAsync(string requestId, RequestStatus status, string? result = null)
    {
        var current = await Ledger.GetAsync(requestId, Token);
        using var document = result is null ? null : System.Text.Json.JsonDocument.Parse(result);
        var moved = await Ledger.TransitionAsync(
            new RequestTransition(requestId, current!.Detail.Revision, status, Time.GetUtcNow(), document?.RootElement), Token);
        Assert.Equal(TransitionDisposition.Committed, moved.Disposition);
    }

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        base.ConfigureWebHost(builder);
        builder.ConfigureAppConfiguration((_, configuration) => configuration.AddInMemoryCollection(
            new Dictionary<string, string?> { ["Requests:Path"] = RuntimeLedgerPath }));
        if (!ledgerAvailable)
        {
            return;
        }

        builder.ConfigureTestServices(services =>
        {
            // One manual clock for admission and dispatch.
            services.AddSingleton<TimeProvider>(Time);
            services.AddSingleton<IRequestAdmissionStore>(Ledger);
            services.AddSingleton<IRequestQueries>(Ledger);
            services.AddSingleton<IRequestNotifications>(this);
            services.AddSingleton<IAdmissionEnvironment>(provider => new Environment(this, provider.GetRequiredService<GatewayRuntime>()));
            services.AddSingleton<IRequestDispatch>(provider => new DispatcherRequestDispatch(new RequestDispatcher(
                Ledger, provider.GetRequiredService<GatewayRuntime>().Data!.Catalog, executor: null, Adapter, Time, this)));
            services.AddRequestApi(new RequestExecutionOptions { MaximumPending = maximumPending });
        });
    }

    protected override void Dispose(bool disposing)
    {
        base.Dispose(disposing);
        if (disposing && Directory.Exists(directory))
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    private sealed class Environment(RequestGatewayFactory factory, GatewayRuntime runtime) : IAdmissionEnvironment
    {
        public string AdapterInstanceId => Adapter;

        public CompiledCatalog? Catalog => runtime.Data?.Catalog;

        public bool CanExecute(string providerId) => factory.ProviderAvailable;
    }
}
