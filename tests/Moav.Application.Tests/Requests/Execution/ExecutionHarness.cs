using System.Text.Json;
using Microsoft.Extensions.Time.Testing;
using Moav.Application.Catalog;
using Moav.Application.Requests.Abstractions;
using Moav.Application.Requests.Execution;
using Moav.Contracts.Catalog;
using Moav.Contracts.Requests;
using Moav.Contracts.Serialization;
using Moav.Provider.Abstractions;

namespace Moav.Application.Tests.Requests.Execution;

/// <summary>A provider double whose executions end only when the test says so.</summary>
internal sealed class GatedExecutor : IOperationExecutor, IProviderHealth
{
    public ProviderHealthSnapshot Current { get; private set; } = new([
        new(ExecutionHarness.Source, SourceConnectivity.Connected, SourceActivity.Active, null, DateTimeOffset.UnixEpoch)]);

    public event EventHandler<ProviderHealthSnapshot>? HealthChanged;

    public void Interrupt()
    {
        Current = new([new(ExecutionHarness.Source, SourceConnectivity.Reconnecting, SourceActivity.Unavailable, null, DateTimeOffset.UnixEpoch)]);
        HealthChanged?.Invoke(this, Current);
    }

    private readonly Lock sync = new();
    private readonly List<Call> calls = [];

    /// <summary>Cooperative handlers stop as soon as their token is signalled; otherwise they ignore it.</summary>
    public bool Cooperative { get; set; }

    public Action<OperationInvocation>? OnCall { get; set; }

    public IReadOnlyList<Call> Calls
    {
        get
        {
            lock (sync)
            {
                return [.. calls];
            }
        }
    }

    public Call For(string requestId) => Calls.Single(c => c.Invocation.RequestId == requestId);

    public Task<OperationResult> ExecuteAsync(
        OperationInvocation invocation, IProgress<RequestProgress> progress, CancellationToken cancellationToken)
    {
        OnCall?.Invoke(invocation);
        var call = new Call(invocation, progress, cancellationToken);
        if (Cooperative)
        {
            cancellationToken.Register(() => call.Completion.TrySetCanceled(cancellationToken));
        }

        lock (sync)
        {
            calls.Add(call);
        }

        return call.Completion.Task;
    }

    internal sealed record Call(OperationInvocation Invocation, IProgress<RequestProgress> Progress, CancellationToken Token)
    {
        public TaskCompletionSource<OperationResult> Completion { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public void Succeed(string json) => Completion.SetResult(OperationResult.Success(ExecutionHarness.Json(json)));
    }
}

/// <summary>A dispatcher over the synthetic operation catalog, a memory ledger and manual time.</summary>
internal sealed class ExecutionHarness : IAsyncDisposable
{
    public const string Source = "demo.uav-a";
    public const string Adapter = "example.adapter";

    private int next;

    public ExecutionHarness(RequestExecutionOptions? options = null, Action<Exception>? onFault = null)
    {
        Catalog = Compile();
        Dispatcher = Create(Catalog, options, onFault);
    }

    public FakeTimeProvider Time { get; } = new(new DateTimeOffset(2030, 1, 1, 0, 0, 0, TimeSpan.Zero));

    public MemoryLedger Ledger { get; } = new();

    public GatedExecutor Provider { get; } = new();

    public CompiledCatalog Catalog { get; }

    public RequestDispatcher Dispatcher { get; }

    public RequestDispatcher Create(CompiledCatalog catalog, RequestExecutionOptions? options = null, Action<Exception>? onFault = null) =>
        new(Ledger, catalog, Provider, Adapter, Time, Ledger, options, onFault);

    /// <summary>The fixture catalog plus independent copies of the acknowledge operation (<c>a.extra-N</c>).</summary>
    public static CompiledCatalog Compile(Func<OperationDescriptor, OperationDescriptor>? change = null)
    {
        var catalog = JsonSerializer.Deserialize<ProviderCatalog>(
            File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "fixtures", "requests", "operations-catalog.json")),
            MoavJson.Options)!;
        var template = catalog.Operations!.Single(o => o.Id == "a.acknowledge");
        OperationDescriptor[] operations =
        [
            .. catalog.Operations!,
            .. Enumerable.Range(1, 4).Select(i => template with { Id = $"a.extra-{i}" }),
        ];
        return CatalogCompiler.Compile(catalog with { Operations = [.. operations.Select(o => change?.Invoke(o) ?? o)] }, Adapter);
    }

    public static JsonElement Json(string text)
    {
        using var document = JsonDocument.Parse(text);
        return document.RootElement.Clone();
    }

    /// <summary>Commits one accepted request, as admission does.</summary>
    public async Task<string> SubmitAsync(string operationId = "a.acknowledge", int? timeoutMs = null, RequestDispatcher? dispatcher = null)
    {
        Assert.True(Catalog.TryGetOperation(Source, operationId, out var plan));
        var id = $"request-{++next}";
        var input = operationId switch
        {
            "a.generate-sample" => """{"count":2}""",
            "a.run-steps" => """{"steps":2,"stepMs":0}""",
            _ => "{}",
        };
        var entity = operationId == "a.generate-sample" ? "unit-a" : null;
        var now = Time.GetUtcNow();
        var context = new RequestExecutionContext(Adapter, Catalog.Revision, plan.SourceRevision, plan.Fingerprint,
            plan.Descriptor.InputSchema, plan.Descriptor.OutputSchema, plan.Descriptor.Cancellable, plan.Descriptor.SupportsProgress,
            plan.ConcurrencyKey, plan.ConcurrencyLimit);
        var result = await Ledger.AdmitAsync(
            new NewRequest(id, new SubmitRequest(Source, operationId, 1, $"key-{next}", Json(input), entity, TimeoutMs: timeoutMs), "f", context,
                now, RequestDeadlines.Resolve(now, plan.Descriptor.Timeout, timeoutMs)),
            (dispatcher ?? Dispatcher).Options.MaximumPending,
            TestContext.Current.CancellationToken);
        Assert.Equal(AdmissionDisposition.Accepted, result.Disposition);
        return id;
    }

    public RequestStatus Status(string requestId) => Ledger[requestId].Detail.Status;

    public Task DispatchAsync() => Dispatcher.DispatchAsync(TestContext.Current.CancellationToken);

    public static async Task UntilAsync(Func<bool> condition)
    {
        var deadline = DateTime.UtcNow.AddSeconds(10);
        while (!condition())
        {
            Assert.True(DateTime.UtcNow < deadline, "The expected state was not reached.");
            await Task.Delay(5, TestContext.Current.CancellationToken);
        }
    }

    public Task UntilStatusAsync(string requestId, RequestStatus status) => UntilAsync(() => Status(requestId) == status);

    public Task UntilCallsAsync(int count) => UntilAsync(() => Provider.Calls.Count == count);

    public Task UntilIdleAsync() => UntilAsync(() => Dispatcher.ActiveExecutions == 0);

    /// <summary>Submits, dispatches and waits for the provider call.</summary>
    public async Task<(string Id, GatedExecutor.Call Call)> StartAsync(string operationId = "a.acknowledge", int? timeoutMs = null)
    {
        var id = await SubmitAsync(operationId, timeoutMs);
        var before = Provider.Calls.Count;
        await DispatchAsync();
        await UntilCallsAsync(before + 1);
        return (id, Provider.For(id));
    }

    public async ValueTask DisposeAsync()
    {
        using var expired = new CancellationTokenSource();
        await expired.CancelAsync();
        await Dispatcher.StopAsync(expired.Token);
    }
}
