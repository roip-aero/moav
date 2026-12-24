using System.Collections.Concurrent;
using System.Collections.Immutable;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.SignalR;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;
using Moav.Application.History.Contracts;
using Moav.Application.History.Models;
using Moav.Contracts.Catalog;
using Moav.Contracts.Observations;
using Moav.Contracts.Quality;
using Moav.Contracts.Serialization;
using Moav.Gateway.Composition;
using Moav.Gateway.Runtime;
using Moav.Provider.Abstractions;

namespace Moav.Gateway.Tests.History.Integration;

/// <summary>A real Kestrel gateway with a scripted provider, a chosen clock and an isolated SQLite database.</summary>
internal sealed class M4Gateway : WebApplicationFactory<Program>
{
    private readonly Dictionary<string, string?> settings;
    private readonly TimeProvider clock;
    private readonly HostFiles files = new();
    private int emitted;

    private M4Gateway(TimeProvider clock, string? database, string revision, int? queueCapacity)
    {
        this.clock = clock;
        Provider = new(Fixtures.Catalog() with { Revision = revision });
        settings = files.Settings();
        settings["Provider:Type"] = "SyntheticUavA";
        settings["History:Enabled"] = database is null ? "false" : "true";
        settings["History:BatchSize"] = "1";
        if (database is not null)
        {
            settings["History:Path"] = database;
        }

        if (queueCapacity is { } capacity)
        {
            settings["Ingestion:SubscriptionQueueCapacity"] = capacity.ToString(System.Globalization.CultureInfo.InvariantCulture);
        }

        UseKestrel(0);
    }

    public ScriptedProvider Provider { get; }

    public ConnectionGate Gate { get; } = new();

    public TimeProvider Clock => clock;

    public Uri Address { get; private set; } = null!;

    public IHistoryStore Store => Services.GetRequiredService<IHistoryStore>();

    private GatewayRuntime Runtime => Services.GetRequiredService<GatewayRuntime>();

    public static async Task<M4Gateway> StartAsync(TimeProvider clock, string? database = null,
        string revision = "demo-a-r1", int? queueCapacity = null, CancellationToken token = default)
    {
        var gateway = new M4Gateway(clock, database, revision, queueCapacity);
        try
        {
            gateway.StartServer();
            var address = gateway.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.First();
            gateway.Address = new(address.Replace("[::]", "127.0.0.1", StringComparison.Ordinal).TrimEnd('/') + "/");
            using var http = new HttpClient { BaseAddress = gateway.Address };
            await Eventually.TrueAsync(async () =>
            {
                using var response = await http.GetAsync(new Uri("health/ready", UriKind.Relative), token);
                return response.IsSuccessStatusCode;
            }, "gateway readiness", ProviderGatewayFactory.StartupGuard);
            return gateway;
        }
        catch
        {
            await gateway.DisposeAsync();
            throw;
        }
    }

    /// <summary>Emits one report per level and waits until each is current state and, with history, committed.</summary>
    public async Task EmitAsync(string entity, IEnumerable<int> levels)
    {
        var sample = Fixtures.Report("valid-unit-a-1");
        foreach (var level in levels)
        {
            var live = Runtime.Data!.Live;
            var next = live.CommittedSequence + 1;
            var recorder = Services.GetRequiredService<HistoryRuntime>().Recorder;
            var committed = recorder?.Status.Committed + 1;
            var data = JsonNode.Parse(sample.Data.GetRawText())!;
            data["sampleLevel"] = level;
            Provider.Emit(new IncomingReport(sample.ProviderId, entity, sample.ReportId, sample.SchemaVersion,
                JsonSerializer.SerializeToElement(data), clock.GetUtcNow(), sample.SourceSessionId,
                $"m4-{Guid.NewGuid():N}-{++emitted}"));
            await Eventually.TrueAsync(() => live.CommittedSequence >= next, "admission");
            if (recorder is not null)
            {
                await Eventually.TrueAsync(() => recorder.Status.Committed >= committed, "commit");
            }
        }
    }

    public void Advance(TimeSpan by) => ((FakeTimeProvider)clock).Advance(by);

    /// <summary>Drops every hub connection and keeps new ones waiting until <see cref="ConnectionGate.Open"/>.</summary>
    public async Task DisconnectAsync()
    {
        Gate.CloseAndAbort();
        await Eventually.TrueAsync(() => Runtime.Data!.Live.SubscriptionCount == 0, "released registrations");
    }

    public async Task RetainAsync(CancellationToken token)
    {
        // Strictly before now: make sure every admitted receipt is older than the cutoff.
        await Task.Delay(TimeSpan.FromMilliseconds(20), token);
        var cutoff = clock.GetUtcNow();
        await Store.ApplyRetentionAsync(new(cutoff), token);
        await Task.Delay(TimeSpan.FromMilliseconds(20), token);
    }

    public object Stats()
    {
        var live = Runtime.Data!.Live;
        var dispatcher = Services.GetRequiredService<Moav.Gateway.Hubs.SubscriptionDispatcher>();
        return new
        {
            subscriptions = live.SubscriptionCount,
            streams = live.InterestedStreamCount,
            loops = dispatcher.ActiveDeliveryLoops,
            connections = dispatcher.ConnectionCount,
        };
    }

    protected override void Dispose(bool disposing)
    {
        base.Dispose(disposing);
        if (disposing)
        {
            files.Dispose();
        }
    }

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        ArgumentNullException.ThrowIfNull(builder);
        builder.UseSetting("OTEL_EXPORTER_OTLP_ENDPOINT", string.Empty);
        builder.UseEnvironment("Production");
        builder.ConfigureAppConfiguration((_, configuration) => configuration.AddInMemoryCollection(settings));
        builder.ConfigureTestServices(services =>
        {
            services.AddSingleton(clock).AddSingleton<IProviderFactory>(new ScriptedProviderFactory(Provider));
            services.Configure<HubOptions>(hub => hub.AddFilter(Gate));
        });
    }

    /// <summary>Loads the invented parity dataset through the history ports.</summary>
    public async Task SeedAsync(JsonElement dataset, CancellationToken token)
    {
        var start = dataset.GetProperty("base").GetDateTimeOffset();
        await Store.SaveCatalogAsync(DatasetCatalog("m4-r1"), token);
        await Store.SaveCatalogAsync(DatasetCatalog("m4-r2"), token);
        var rows = ImmutableArray.CreateBuilder<AcceptedOccurrence>();
        var index = 0;
        foreach (var row in dataset.GetProperty("rows").EnumerateArray())
        {
            index++;
            var origin = row.GetProperty("origin").GetString()!;
            var revision = row.GetProperty("revision").GetString()!;
            DateTimeOffset? source = row.GetProperty("source") is { ValueKind: JsonValueKind.Number } value
                ? start.AddSeconds(value.GetInt32())
                : null;
            var received = start.AddSeconds(row.GetProperty("received").GetInt32());
            var flags = row.TryGetProperty("flags", out var text)
                ? Enum.Parse<ObservationFlags>(text.GetString()!, ignoreCase: true)
                : ObservationFlags.None;
            var data = row.GetProperty("data").Clone();
            var report = new ReportObservation(origin, "a", "test.packet", revision, 1, "run", $"m4-{index}", "m4-seed",
                index, $"m4-ref-{index:00}", source, received, data, Validity.Valid, flags);
            var signals = DatasetCatalog(revision).Signals.Where(s => s.ProviderId == origin).Select(descriptor =>
            {
                var present = data.TryGetProperty(descriptor.ValuePath[1..], out var item);
                var availability = !present ? Availability.Absent
                    : item.ValueKind == JsonValueKind.Null ? Availability.Null : Availability.Present;
                return new SignalObservation(origin, "a", descriptor.Id, report.ReportId, report.ObservationRef, revision,
                    report.GatewaySessionId, index, source, received, source ?? received, present ? item : null,
                    availability, Validity.Valid, flags);
            });
            rows.Add(new(report, [.. signals], 7));
        }

        await Store.WriteBatchAsync(rows.ToImmutable(), token);
        var gap = dataset.GetProperty("gap");
        await Store.RecordLossAsync(new(new(start.AddSeconds(gap.GetProperty("from").GetInt32()),
            start.AddSeconds(gap.GetProperty("to").GetInt32())), gap.GetProperty("reason").GetString()!, false,
            gap.GetProperty("lost").GetInt64()), token);
    }

    private static CatalogManifest DatasetCatalog(string revision)
    {
        string[] origins = ["test.one", "test.two"];
        SignalDescriptor Signal(string origin, string id, string path, LogicalValueType type, IReadOnlyList<string>? values = null) =>
            new(origin, id, "test.packet", path, type, id, null, null, values, null, null, null, [], []);
        return new("1.0", revision, "test.adapter",
            [.. origins.Select(p => new SourceDescriptor(p, p, revision, []))],
            [.. origins.Select(p => new EntityDescriptor(p, "a", "A"))],
            [.. origins.Select(p => new ReportDescriptor(p, "test.packet", "Packet", "test.schema", 1, true, null, [], []))],
            [
                Signal("test.one", "test.number", "/n", LogicalValueType.UInt64),
                Signal("test.one", "test.flag", "/f", LogicalValueType.Boolean),
                Signal("test.one", "test.mode", "/m", LogicalValueType.Enum, ["idle", "busy"]),
                Signal("test.two", "test.number", "/n", LogicalValueType.Decimal),
            ],
            [new("test.schema", 1, JsonSerializer.Deserialize<JsonElement>("""{"type":"object"}""", MoavJson.Options))]);
    }
}

/// <summary>Test-only hub filter: tracks connections, aborts them and delays reconnects.</summary>
internal sealed class ConnectionGate : IHubFilter
{
    private readonly ConcurrentDictionary<string, HubCallerContext> contexts = new(StringComparer.Ordinal);
    private volatile TaskCompletionSource? closed;

    public void CloseAndAbort()
    {
        closed = new(TaskCreationOptions.RunContinuationsAsynchronously);
        foreach (var context in contexts.Values)
        {
            // Aborting the request looks like a network failure, so clients reconnect automatically.
            context.GetHttpContext()!.Abort();
        }
    }

    public void Open()
    {
        closed?.TrySetResult();
        closed = null;
    }

    public async Task OnConnectedAsync(HubLifetimeContext context, Func<HubLifetimeContext, Task> next)
    {
        if (closed is { } gate)
        {
            await gate.Task.WaitAsync(TimeSpan.FromSeconds(20), context.Context.ConnectionAborted);
        }

        contexts[context.Context.ConnectionId] = context.Context;
        await next(context);
    }

    public Task OnDisconnectedAsync(HubLifetimeContext context, Exception? exception, Func<HubLifetimeContext, Exception?, Task> next)
    {
        contexts.TryRemove(context.Context.ConnectionId, out _);
        return next(context, exception);
    }
}
