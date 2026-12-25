using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Time.Testing;
using Moav.Provider.Abstractions;

namespace Moav.Gateway.Tests.Telemetry;

[Collection<IsolatedTelemetry>]
public sealed class SourceActivityTests
{
    private const string Source = "demo.uav-a";

    [Theory]
    [InlineData(SourceActivity.Paused, "paused", 0)]
    [InlineData(SourceActivity.Silent, "silent", 1)]
    [InlineData(SourceActivity.Degraded, "degraded", 0)]
    [InlineData(SourceActivity.Unavailable, "unavailable", 1)]
    public async Task Each_activity_is_a_distinct_transition_and_only_an_interruption_is_a_source_gap(
        SourceActivity activity, string label, int gaps)
    {
        using var recorder = new MeasurementRecorder();
        var clock = new FakeTimeProvider(Synthetic.Start);
        var provider = new ScriptedProvider(Fixtures.Catalog());
        await using var host = new TelemetryHost { Scripted = provider, Clock = clock };
        await host.WaitUntilReadyAsync();

        provider.Change(Source, SourceConnectivity.Connected, activity);
        // The same state again is not a transition.
        provider.Change(Source, SourceConnectivity.Connected, activity);
        recorder.Observe();

        Assert.Equal(1, recorder.Sum("moav.gateway.source.transitions", ("moav.provider", Source), ("moav.activity", label)));
        Assert.Equal(gaps, recorder.Sum("moav.gateway.source.gaps", ("moav.provider", Source)));
        Assert.Equal(1, recorder.Sum("moav.gateway.source.state", ("moav.activity", label)));
        Assert.Equal(0, recorder.Sum("moav.gateway.delivery.lost") + recorder.Sum("moav.ingestion.lost"));
    }

    [Fact]
    public async Task A_flapping_source_is_counted_every_time_but_logged_once_a_minute()
    {
        using var recorder = new MeasurementRecorder();
        using var logs = new LogRecorder();
        var clock = new FakeTimeProvider(Synthetic.Start);
        var provider = new ScriptedProvider(Fixtures.Catalog());
        await using var host = new TelemetryHost
        {
            Scripted = provider,
            Clock = clock,
            Services_ = services => services.AddSingleton<ILoggerProvider>(logs),
        };
        await host.WaitUntilReadyAsync();
        int Logged() => logs.Entries.Count(e => e.Message.StartsWith($"Source {Source} is silent", StringComparison.Ordinal));
        void Flap()
        {
            provider.Change(Source, SourceConnectivity.Connected, SourceActivity.Silent);
            provider.Change(Source, SourceConnectivity.Connected, SourceActivity.Active);
        }

        Flap();
        Flap();
        clock.Advance(TimeSpan.FromSeconds(59));
        Flap();

        Assert.Equal(1, Logged());
        Assert.Equal(3, recorder.Sum("moav.gateway.source.gaps"));

        clock.Advance(TimeSpan.FromSeconds(1));
        Flap();
        Assert.Equal(2, Logged());
    }
}
