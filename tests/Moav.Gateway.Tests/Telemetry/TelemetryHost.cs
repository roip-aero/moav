using System.Collections.Concurrent;
using System.Diagnostics.Metrics;
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Time.Testing;
using Moav.Gateway.Composition;
using Moav.Provider.Abstractions;

namespace Moav.Gateway.Tests.Telemetry;

/// <summary>Meter and activity listeners are process-wide, so these tests run alone.</summary>
[CollectionDefinition(DisableParallelization = true)]
public sealed class IsolatedTelemetry;

/// <summary>The gateway with optional scripted provider, manual clock and extra services.</summary>
internal sealed class TelemetryHost(Dictionary<string, string?>? overrides = null) : ProviderGatewayFactory(overrides ?? [])
{
    public ScriptedProvider? Scripted { get; init; }

    public TimeProvider? Clock { get; init; }

    public Action<IServiceCollection>? Services_ { get; init; }

    /// <summary>Settings that must be visible while the host is being built.</summary>
    public Dictionary<string, string> HostSettings { get; } = [];

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        base.ConfigureWebHost(builder);
        foreach (var (key, value) in HostSettings)
        {
            builder.UseSetting(key, value);
        }

        builder.ConfigureTestServices(services =>
        {
            if (Clock is { } clock)
            {
                services.AddSingleton(clock);
            }

            if (Scripted is { } provider)
            {
                services.AddSingleton<IProviderFactory>(new ScriptedProviderFactory(provider));
            }

            Services_?.Invoke(services);
        });
    }
}

internal static class Synthetic
{
    public static DateTimeOffset Start => Fixtures.Report("valid-unit-a-1").SourceTimestamp!.Value;

    /// <summary>A report of unit-a; <paramref name="change"/> edits its payload.</summary>
    public static IncomingReport Report(string observationId, int second = 0, Action<JsonNode>? change = null)
    {
        var sample = Fixtures.Report("valid-unit-a-1");
        var data = JsonNode.Parse(sample.Data.GetRawText())!;
        change?.Invoke(data);
        return new IncomingReport(sample.ProviderId, sample.EntityId, sample.ReportId, sample.SchemaVersion,
            JsonSerializer.SerializeToElement(data), Start.AddSeconds(second), sample.SourceSessionId, observationId);
    }

    /// <summary>Waits for a condition while moving the manual clock, so batching, flushing and timeouts progress.</summary>
    public static Task AdvanceUntilAsync(FakeTimeProvider clock, Func<bool> condition, string what, int stepMs = 20) =>
        Eventually.TrueAsync(() =>
        {
            if (condition())
            {
                return true;
            }

            clock.Advance(TimeSpan.FromMilliseconds(stepMs));
            return false;
        }, what, ProviderGatewayFactory.StartupGuard);
}

internal sealed record Measured(string Meter, string Name, double Value, Dictionary<string, object?> Tags);

/// <summary>Records every measurement of every Moav meter.</summary>
internal sealed class MeasurementRecorder : IDisposable
{
    private readonly MeterListener listener = new();

    public MeasurementRecorder()
    {
        listener.InstrumentPublished = (instrument, owner) =>
        {
            if (instrument.Meter.Name.StartsWith("Moav.", StringComparison.Ordinal))
            {
                owner.EnableMeasurementEvents(instrument);
            }
        };
        listener.SetMeasurementEventCallback<long>((i, v, tags, _) => Add(i, v, tags));
        listener.SetMeasurementEventCallback<int>((i, v, tags, _) => Add(i, v, tags));
        listener.SetMeasurementEventCallback<double>((i, v, tags, _) => Add(i, v, tags));
        listener.Start();
    }

    public ConcurrentQueue<Measured> All { get; } = new();

    public void Observe() => listener.RecordObservableInstruments();

    public double Sum(string name, params (string Key, string Value)[] tags) => All
        .Where(m => m.Name == name && tags.All(t => Convert.ToString(m.Tags.GetValueOrDefault(t.Key), CultureInfo.InvariantCulture) == t.Value))
        .Sum(m => m.Value);

    public bool Saw(string meter, string name) => All.Any(m => m.Meter == meter && m.Name == name);

    public void Dispose() => listener.Dispose();

    private void Add(Instrument instrument, double value, ReadOnlySpan<KeyValuePair<string, object?>> tags)
    {
        var copy = new Dictionary<string, object?>(StringComparer.Ordinal);
        foreach (var tag in tags)
        {
            copy[tag.Key] = tag.Value;
        }

        All.Enqueue(new(instrument.Meter.Name, instrument.Name, value, copy));
    }
}

/// <summary>Records every log entry: message, structured values, scopes and exception.</summary>
internal sealed class LogRecorder : ILoggerProvider
{
    public ConcurrentQueue<(string Category, LogLevel Level, string Message, string Everything)> Entries { get; } = new();

    public ILogger CreateLogger(string categoryName) => new Sink(this, categoryName);

    public void Dispose()
    {
    }

    private static string Describe(object? state)
    {
        var text = Convert.ToString(state, CultureInfo.InvariantCulture) ?? string.Empty;
        return state is IEnumerable<KeyValuePair<string, object?>> values
            ? text + string.Concat(values.Select(v => $" {v.Key}={Convert.ToString(v.Value, CultureInfo.InvariantCulture)}"))
            : text;
    }

    private sealed class Sink(LogRecorder owner, string category) : ILogger
    {
        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull
        {
            owner.Entries.Enqueue((category, LogLevel.None, string.Empty, Describe(state)));
            return null;
        }

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            var message = formatter(state, exception);
            owner.Entries.Enqueue((category, logLevel, message, $"{message} {Describe(state)} {exception}"));
        }
    }
}
