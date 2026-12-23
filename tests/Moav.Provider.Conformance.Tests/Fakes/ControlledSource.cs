using System.Threading.Channels;
using Microsoft.Extensions.Time.Testing;
using Moav.Provider.Abstractions;

namespace Moav.Provider.Conformance.Tests.Fakes;

internal enum Injection { Normal, Suppress, Duplicate, Delay, Malformed, Null, OmitTime }

internal readonly record struct ScriptCounts(int Attempted, int Suppressed, int Emitted, int Duplicate, int Delayed, int Malformed);

// A single script driver advances each source independently of the asynchronous reader.
internal sealed class ControlledSource(SourceProfile profile, FakeTimeProvider clock, int seed) :
    IReportSource, IProviderLifecycle, IMetadataProvider, IProviderHealth
{
    private readonly ProviderCatalog catalog = profile.Catalog();
    // A reader may attach before StartAsync. Each stop seals just that session's queue.
    private Channel<IncomingReport> output = Channel.CreateBounded<IncomingReport>(2);
    private IncomingReport? delayed;
    public ScriptCounts Counts { get; private set; }
    private string? session;
    private bool disposed;

    public ProviderHealthSnapshot Current { get; private set; } =
        new([new(profile.Origin, SourceConnectivity.Initializing, SourceActivity.Unavailable, null, clock.GetUtcNow())]);
    public event EventHandler<ProviderHealthSnapshot>? HealthChanged;

    public ValueTask<ProviderCatalog> LoadCatalogAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return ValueTask.FromResult(catalog);
    }

    private void Transition(SourceConnectivity connectivity, SourceActivity activity)
    {
        Current = new([new(profile.Origin, connectivity, activity, activity.ToString(), clock.GetUtcNow())]);
        HealthChanged?.Invoke(this, Current);
    }

    public Task InitializeAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        ObjectDisposedException.ThrowIf(disposed, this);
        if (Current.Sources[0].Connectivity == SourceConnectivity.Initializing)
        {
            Transition(SourceConnectivity.Connected, SourceActivity.Unavailable);
        }

        return Task.CompletedTask;
    }

    public Task StartGate { get; set; } = Task.CompletedTask;
    public int Starts { get; private set; }

    public async Task StartAsync(CancellationToken cancellationToken)
    {
        Starts++;
        await StartGate.WaitAsync(cancellationToken);
        cancellationToken.ThrowIfCancellationRequested();
        ObjectDisposedException.ThrowIf(disposed, this);
        if (session is null)
        {
            Counts = default;
            delayed = null;
            session = Guid.NewGuid().ToString("N");
            Transition(SourceConnectivity.Connected, SourceActivity.Active);
        }
    }

    public void Pause() => Transition(SourceConnectivity.Connected, SourceActivity.Paused);
    public void Silence() => Transition(SourceConnectivity.Connected, SourceActivity.Silent);
    public void Interrupt() => Transition(SourceConnectivity.Reconnecting, SourceActivity.Unavailable);
    public void Resume() => Transition(SourceConnectivity.Connected, SourceActivity.Active);

    public async Task BurstAsync(int size, CancellationToken token)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(size, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(size, 64);
        for (var i = 0; i < size; i++)
        {
            await StepAsync(token);
        }
    }

    // Each manual tick attempts one slot, even when inactive. A delayed slot is held
    // until the next emitted slot has overtaken it. Only one slot may be held.
    public async Task StepAsync(CancellationToken token, Injection injection = Injection.Normal)
    {
        token.ThrowIfCancellationRequested();
        if (session is null)
        {
            throw new InvalidOperationException("Start the source before advancing it.");
        }

        var writer = output.Writer;
        if (injection == Injection.Delay && delayed is not null)
        {
            throw new InvalidOperationException("A slot is already delayed.");
        }

        clock.Advance(TimeSpan.FromSeconds(1));
        var sequence = Counts.Attempted + 1;
        Counts = Counts with { Attempted = sequence };
        if (injection == Injection.Suppress || Current.Sources[0].Activity != SourceActivity.Active)
        {
            Counts = Counts with { Suppressed = Counts.Suppressed + 1 };
            return;
        }

        using var document = profile.Payload(seed + sequence, injection);
        var report = new IncomingReport(profile.Origin, profile.Entity, profile.Report, 1, document.RootElement,
            injection == Injection.OmitTime ? null : clock.GetUtcNow(), session, $"slot-{sequence}");
        if (injection == Injection.Delay)
        {
            delayed = report;
            Counts = Counts with { Delayed = Counts.Delayed + 1 };
            return;
        }

        await EmitAsync(report);
        if (injection == Injection.Malformed)
        {
            Counts = Counts with { Malformed = Counts.Malformed + 1 };
        }
        else if (injection == Injection.Duplicate)
        {
            await EmitAsync(report);
            Counts = Counts with { Duplicate = Counts.Duplicate + 1 };
        }

        if (delayed is { } held)
        {
            await EmitAsync(held);
            delayed = null;
        }

        async Task EmitAsync(IncomingReport item)
        {
            await writer.WriteAsync(item, token);
            Counts = Counts with { Emitted = Counts.Emitted + 1 };
        }
    }

    public IAsyncEnumerable<IncomingReport> ReadAsync(CancellationToken cancellationToken) =>
        output.Reader.ReadAllAsync(cancellationToken);

    public Task StopAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (Current.Sources[0].Connectivity != SourceConnectivity.Stopped || disposed)
        {
            output.Writer.TryComplete();
            session = null;
            delayed = null;
            if (!disposed)
            {
                output = Channel.CreateBounded<IncomingReport>(2);
            }
        }

        if (Current.Sources[0].Connectivity != SourceConnectivity.Stopped)
        {
            Transition(SourceConnectivity.Stopped, SourceActivity.Unavailable);
        }

        return Task.CompletedTask;
    }

    public Task ReleaseAsync(CancellationToken cancellationToken)
    {
        disposed = true;
        return StopAsync(CancellationToken.None);
    }

    public ValueTask DisposeAsync() => new(ReleaseAsync(CancellationToken.None));
}
