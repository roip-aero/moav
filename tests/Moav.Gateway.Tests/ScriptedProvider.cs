using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Threading.Channels;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Moav.Contracts.Serialization;
using Moav.Gateway.Composition;
using Moav.Provider.Abstractions;

namespace Moav.Gateway.Tests;

/// <summary>Shared a.overview contract fixtures copied to the test output.</summary>
internal static class Fixtures
{
    public static readonly string Root = Path.Combine(AppContext.BaseDirectory, "fixtures", "a-overview");

    public static ProviderCatalog Catalog() =>
        JsonSerializer.Deserialize<ProviderCatalog>(File.ReadAllText(Path.Combine(Root, "catalog.json")), MoavJson.Options)!;

    public static string ReportText(string name) => File.ReadAllText(Path.Combine(Root, "reports", name + ".json"));

    public static IncomingReport Report(string name) => JsonSerializer.Deserialize<IncomingReport>(ReportText(name), MoavJson.Options)!;

    public static JsonDocument Extractions() => JsonDocument.Parse(File.ReadAllText(Path.Combine(Root, "expected", "extractions.json")));
}

/// <summary>A provider whose catalog and reports are supplied by the test. Reports are emitted explicitly.</summary>
internal sealed class ScriptedProvider(ProviderCatalog catalog) : IMetadataProvider, IReportSource, IProviderLifecycle, IProviderHealth, IProviderDiagnostics, IOperationExecutor
{
    public Task<OperationResult> ExecuteAsync(OperationInvocation invocation, IProgress<Moav.Contracts.Requests.RequestProgress> progress,
        CancellationToken cancellationToken) => Task.FromResult(OperationResult.Failure("TEST", "Scripted failure"));

    public ProviderHealthSnapshot Current { get; private set; } = new([.. catalog.Sources.Select(s =>
        new SourceHealth(s.ProviderId, SourceConnectivity.Connected, SourceActivity.Active, null, DateTimeOffset.UnixEpoch))]);

    public event EventHandler<ProviderHealthSnapshot>? HealthChanged;

    public IReadOnlyList<SyntheticCounts> GetCounts() =>
        [.. Current.Sources.Select(s => new SyntheticCounts(s.ProviderId, 9, 2, 7, 1, 3, 4))];

    public void Change(string id, SourceConnectivity connectivity, SourceActivity activity = SourceActivity.Unavailable)
    {
        Current = new([.. Current.Sources.Select(s => s.ProviderId != id ? s :
            new SourceHealth(id, connectivity, activity, "test", s.ChangedAt.AddSeconds(1)))]);
        HealthChanged?.Invoke(this, Current);
    }

    private readonly Channel<IncomingReport> reports = Channel.CreateUnbounded<IncomingReport>(new UnboundedChannelOptions { SingleReader = true });

    public Func<string, Task> OnShutdown { get; init; } = _ => Task.CompletedTask;

    public bool Initialized { get; private set; }

    public bool Started { get; private set; }

    public bool Released { get; private set; }

    public void Emit(IncomingReport report) => Assert.True(reports.Writer.TryWrite(report));

    public ValueTask<ProviderCatalog> LoadCatalogAsync(CancellationToken cancellationToken) => ValueTask.FromResult(catalog);

    public async IAsyncEnumerable<IncomingReport> ReadAsync([EnumeratorCancellation] CancellationToken cancellationToken)
    {
        await foreach (var report in reports.Reader.ReadAllAsync(cancellationToken))
        {
            yield return report;
        }
    }

    public Task InitializeAsync(CancellationToken cancellationToken)
    {
        Initialized = true;
        return Task.CompletedTask;
    }

    public Task StartAsync(CancellationToken cancellationToken)
    {
        Started = true;
        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken)
    {
        reports.Writer.TryComplete();
        return OnShutdown("stop");
    }

    public async Task ReleaseAsync(CancellationToken cancellationToken)
    {
        await OnShutdown("release");
        Released = true;
        reports.Writer.TryComplete();
    }

    public async ValueTask DisposeAsync()
    {
        await OnShutdown("dispose");
        Released = true;
        reports.Writer.TryComplete();
    }
}

/// <summary>Composes a fixed provider instance in place of the configured adapter.</summary>
internal sealed class ScriptedProviderFactory(ScriptedProvider provider) : IProviderFactory
{
    public ComposedProvider? Create(ProviderOptions options, TimeProvider time) => new(provider, provider, provider) { Operations = provider };
}

/// <summary>Hosts the gateway with a <see cref="ScriptedProvider"/> through the provider factory seam.</summary>
internal sealed class ScriptedGatewayFactory(ScriptedProvider provider, Dictionary<string, string?>? overrides = null)
    : ProviderGatewayFactory(overrides ?? [])
{
    public TimeProvider Clock { get; init; } = TimeProvider.System;

    public ScriptedProvider Provider { get; } = provider;

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        base.ConfigureWebHost(builder);
        builder.ConfigureTestServices(services => services.AddSingleton(Clock).AddSingleton<IProviderFactory>(new ScriptedProviderFactory(Provider)));
    }
}
