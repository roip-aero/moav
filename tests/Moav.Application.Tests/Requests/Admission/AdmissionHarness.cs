using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Time.Testing;
using Moav.Application.Catalog;
using Moav.Application.Requests.Abstractions;
using Moav.Application.Requests.Admission;
using Moav.Application.Requests.Execution;
using Moav.Contracts.Requests;
using Moav.Contracts.Serialization;
using Moav.Infrastructure.Sqlite.Requests;
using Moav.Provider.Abstractions;

namespace Moav.Application.Tests.Requests.Admission;

/// <summary>Admission over a real SQLite ledger, the synthetic operation catalog and manual time.</summary>
internal sealed class AdmissionHarness : IAdmissionEnvironment, IRequestDispatch, IRequestNotifications, IDisposable
{
    public const string Adapter = "example.adapter";

    private readonly string directory = Directory.CreateTempSubdirectory("moav-admission-").FullName;
    private readonly List<RequestEvent> committed = [];

    public AdmissionHarness(int maximumPending = 100, Func<IRequestAdmissionStore, IRequestAdmissionStore>? wrap = null)
    {
        LedgerPath = Path.Combine(directory, "requests.db");
        Ledger = new SqliteRequestLedger(LedgerPath);
        Catalog = Compile();
        Service = new RequestAdmissionService(
            wrap?.Invoke(Ledger) ?? Ledger, this, this, this, Time, new RequestExecutionOptions { MaximumPending = maximumPending });
    }

    public FakeTimeProvider Time { get; } = new(new DateTimeOffset(2030, 1, 1, 0, 0, 0, TimeSpan.Zero));

    public string LedgerPath { get; }

    public SqliteRequestLedger Ledger { get; }

    public RequestAdmissionService Service { get; }

    public string AdapterInstanceId => Adapter;

    public CompiledCatalog? Catalog { get; set; }

    public bool Available { get; set; } = true;

    public int Signals { get; private set; }

    public IReadOnlyList<RequestEvent> Notified => committed;

    public bool CanExecute(string providerId) => Available;

    public void Signal() => Signals++;

    public Task<CancellationOutcome> CancelAsync(string requestId, CancellationToken cancellationToken) =>
        throw new NotSupportedException();

    public void Committed(StoredRequest request, RequestEvent committed)
    {
        lock (this.committed)
        {
            this.committed.Add(committed);
        }
    }

    /// <summary>
    /// The fixture catalog. <c>a.generate-sample</c> accepts any JSON so fingerprint and input limit cases reach admission.
    /// </summary>
    public static CompiledCatalog Compile(string? outputSchema = null)
    {
        var document = JsonNode.Parse(File.ReadAllText(Fixture("operations-catalog.json")))!;
        var schema = document["schemas"]!.AsArray().Single(s => (string?)s!["schemaId"] == "a.generate-sample.input")!;
        schema["schema"] = JsonNode.Parse("""{"$schema":"https://json-schema.org/draft/2020-12/schema"}""");
        if (outputSchema is not null)
        {
            var output = document["schemas"]!.AsArray().Single(s => (string?)s!["schemaId"] == "a.generate-sample.output")!;
            output["schema"] = JsonNode.Parse(outputSchema);
        }

        return CatalogCompiler.Compile(document.Deserialize<ProviderCatalog>(MoavJson.Options)!, Adapter);
    }

    public static string Fixture(string name) => Path.Combine(AppContext.BaseDirectory, "fixtures", "requests", name);

    /// <summary>A valid submission of <c>a.generate-sample</c>, optionally changed.</summary>
    public static JsonObject Submission(Action<JsonObject>? change = null)
    {
        var submission = JsonNode.Parse(
            """{"providerId":"demo.uav-a","operationId":"a.generate-sample","operationVersion":1,"entityId":"unit-a","idempotencyKey":"k","input":{"count":5}}""")!
            .AsObject();
        change?.Invoke(submission);
        return submission;
    }

    public Task<AdmissionOutcome> SubmitAsync(string body) =>
        Service.SubmitAsync(Encoding.UTF8.GetBytes(body), TestContext.Current.CancellationToken);

    public Task<AdmissionOutcome> SubmitAsync(Action<JsonObject>? change = null) => SubmitAsync(Submission(change).ToJsonString());

    public async Task<int> CountAsync() =>
        (await Ledger.QueryAsync(new RequestQuery(Limit: 1000), TestContext.Current.CancellationToken)).Items.Length;

    public void Dispose() => Directory.Delete(directory, recursive: true);
}
