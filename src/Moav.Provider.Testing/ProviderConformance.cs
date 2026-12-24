using System.Text.Json;
using Moav.Contracts.Catalog;
using Moav.Provider.Abstractions;

namespace Moav.Provider.Testing;

/// <summary>Settings of a conformance run.</summary>
public sealed record ProviderConformanceOptions
{
    /// <summary>Longest wait for any single provider call or read.</summary>
    public TimeSpan Timeout { get; init; } = TimeSpan.FromSeconds(10);

    /// <summary>Clock for the deadline shared by all reads while draining a stream.</summary>
    public TimeProvider DrainTimeProvider { get; init; } = TimeProvider.System;

    /// <summary>Ticks whose reports are checked against the catalog.</summary>
    public int Ticks { get; init; } = 3;

    /// <summary>Optional full JSON Schema validation. See <see cref="ReportConformance.Check"/>.</summary>
    public Func<SchemaDescriptor, JsonElement, string?>? SchemaValidator { get; init; }
}

/// <summary>
/// Behavioral checks of the public provider ports. Problems are returned as diagnostics, not thrown; only cancellation
/// of the caller's token throws.
/// </summary>
public static class ProviderConformance
{
    /// <summary>Runs every check, each on a fresh instance from <paramref name="factory"/> which is disposed afterwards.</summary>
    public static async Task<ConformanceResult> CheckAsync(
        Func<ProviderUnderTest> factory,
        ProviderConformanceOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(factory);
        Func<ProviderUnderTest, ProviderConformanceOptions?, CancellationToken, Task<ConformanceResult>>[] checks =
            [CheckCatalogAsync, CheckReportsAsync, CheckStopBeforeStartAsync, CheckCancellationAsync, CheckShutdownAsync];
        var found = new List<ConformanceDiagnostic>();
        foreach (var check in checks)
        {
            cancellationToken.ThrowIfCancellationRequested();
            found.AddRange((await check(factory(), options, cancellationToken).ConfigureAwait(false)).Diagnostics);
        }

        return new(found);
    }

    /// <summary>The catalog loads, is structurally valid and is the same on every load. Disposes <paramref name="provider"/>.</summary>
    public static Task<ConformanceResult> CheckCatalogAsync(
        ProviderUnderTest provider, ProviderConformanceOptions? options = null, CancellationToken cancellationToken = default) =>
        RunAsync(provider, options, async run =>
        {
            var first = await run.CatalogAsync().ConfigureAwait(false);
            run.Found.AddRange(CatalogConformance.Check(first).Diagnostics);
            var second = await run.CatalogAsync().ConfigureAwait(false);
            if (JsonSerializer.Serialize(first) != JsonSerializer.Serialize(second))
            {
                run.Add("catalog.revision.unstable", "catalog", "Two loads returned different catalogs.");
            }
        }, cancellationToken);

    /// <summary>
    /// Reports of several ticks conform to the catalog and their payloads stay unchanged after disposal. Disposes
    /// <paramref name="provider"/>.
    /// </summary>
    public static Task<ConformanceResult> CheckReportsAsync(
        ProviderUnderTest provider, ProviderConformanceOptions? options = null, CancellationToken cancellationToken = default) =>
        RunAsync(provider, options, async run =>
        {
            var catalog = await run.CatalogAsync().ConfigureAwait(false);
            await run.InitializeAsync().ConfigureAwait(false);
            await run.StartAsync().ConfigureAwait(false);
            var reader = run.Attach();
            var payloads = new List<(IncomingReport Report, string Json)>();
            for (var tick = 0; tick < run.Options.Ticks; tick++)
            {
                await run.AdvanceAsync().ConfigureAwait(false);
                for (var i = 0; i < run.Provider.ReportsPerTick; i++)
                {
                    var report = await reader.ReportAsync().ConfigureAwait(false);
                    payloads.Add((report, report.Data.GetRawText()));
                    run.Found.AddRange(ReportConformance.Check(catalog, report, run.Options.SchemaValidator).Diagnostics);
                }
            }

            await run.StopAsync().ConfigureAwait(false);
            await run.Step("lifecycle.dispose", "DisposeAsync", () => run.Provider.DisposeAsync().AsTask()).ConfigureAwait(false);
            foreach (var (report, json) in payloads)
            {
                if (report.Data.ValueKind != JsonValueKind.Object || report.Data.GetRawText() != json)
                {
                    run.Add("report.payload.mutated", report.ReportId, "A yielded payload changed afterwards.");
                }
            }
        }, cancellationToken);

    /// <summary>
    /// Stopping an initialized, never started provider completes an attached reader, and it can still start. Disposes
    /// <paramref name="provider"/>.
    /// </summary>
    public static Task<ConformanceResult> CheckStopBeforeStartAsync(
        ProviderUnderTest provider, ProviderConformanceOptions? options = null, CancellationToken cancellationToken = default) =>
        RunAsync(provider, options, async run =>
        {
            await run.InitializeAsync().ConfigureAwait(false);
            var reader = run.Attach();
            reader.ExpectPending();
            await run.StopAsync().ConfigureAwait(false);
            await reader.ExpectEndAsync("lifecycle.stop.readPending", "StopAsync").ConfigureAwait(false);
            run.ExpectStopped();
            await run.StartAsync().ConfigureAwait(false);
            var restarted = run.Attach();
            await run.AdvanceAsync().ConfigureAwait(false);
            await restarted.ReportAsync().ConfigureAwait(false);
        }, cancellationToken);

    /// <summary>
    /// Cancelling wakes a pending read before and after start, and a cancelled token prevents starting. Disposes
    /// <paramref name="provider"/>.
    /// </summary>
    public static Task<ConformanceResult> CheckCancellationAsync(
        ProviderUnderTest provider, ProviderConformanceOptions? options = null, CancellationToken cancellationToken = default) =>
        RunAsync(provider, options, async run =>
        {
            await run.InitializeAsync().ConfigureAwait(false);
            var waiting = run.Attach();
            waiting.ExpectPending();
            await waiting.CancelAsync().ConfigureAwait(false);
            try
            {
                await run.Provider.Lifecycle.StartAsync(new CancellationToken(true))
                    .WaitAsync(run.Options.Timeout, cancellationToken).ConfigureAwait(false);
                run.Add("cancellation.start.ignored", "StartAsync", "Completed although its token was already cancelled.");
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
            }

            await run.StartAsync().ConfigureAwait(false);
            await run.Attach().CancelAsync().ConfigureAwait(false);
        }, cancellationToken);

    /// <summary>
    /// Start and stop are idempotent, health follows them and notifies, and stop or disposal completes pending reads.
    /// Disposes <paramref name="provider"/>.
    /// </summary>
    public static Task<ConformanceResult> CheckShutdownAsync(
        ProviderUnderTest provider, ProviderConformanceOptions? options = null, CancellationToken cancellationToken = default) =>
        RunAsync(provider, options, async run =>
        {
            var catalog = await run.CatalogAsync().ConfigureAwait(false);
            ProviderHealthSnapshot? notified = null;
            run.Provider.Health.HealthChanged += (_, snapshot) => notified = snapshot;
            await run.InitializeAsync().ConfigureAwait(false);
            var attachedEarly = run.Attach();
            await run.StartAsync().ConfigureAwait(false);
            await run.StartAsync().ConfigureAwait(false);
            var health = run.Provider.Health.Current.Sources;
            if (!health.Select(s => s.ProviderId).Order(StringComparer.Ordinal)
                .SequenceEqual(catalog.Sources.Select(s => s.ProviderId).Order(StringComparer.Ordinal)))
            {
                run.Add("lifecycle.health.sources", "Current", "Health does not list exactly the catalog's sources.");
            }

            if (health.Any(s => s.Connectivity is SourceConnectivity.Initializing or SourceConnectivity.Faulted
                or SourceConnectivity.Stopping or SourceConnectivity.Stopped))
            {
                run.Add("lifecycle.health.started", "Current", "A started source does not report a live connectivity state.");
            }

            run.ExpectNotified(notified);
            await run.AdvanceAsync().ConfigureAwait(false);
            for (var i = 0; i < run.Provider.ReportsPerTick; i++)
            {
                await attachedEarly.ReportAsync().ConfigureAwait(false);
            }

            await run.StopAsync().ConfigureAwait(false);
            await run.StopAsync().ConfigureAwait(false);
            await attachedEarly.ExpectEndAsync("lifecycle.stop.readPending", "StopAsync").ConfigureAwait(false);
            run.ExpectStopped();
            run.ExpectNotified(notified);

            await run.StartAsync().ConfigureAwait(false);
            var disposed = run.Attach();
            await run.Step("lifecycle.release", "ReleaseAsync",
                () => run.Provider.Lifecycle.ReleaseAsync(cancellationToken)).ConfigureAwait(false);
            await disposed.ExpectEndAsync("lifecycle.release.readPending", "ReleaseAsync").ConfigureAwait(false);
            run.ExpectStopped();
        }, cancellationToken);

    private static async Task<ConformanceResult> RunAsync(
        ProviderUnderTest provider,
        ProviderConformanceOptions? options,
        Func<Run, Task> scenario,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(provider);
        var run = new Run(provider, options ?? new(), cancellationToken);
        try
        {
            await scenario(run).ConfigureAwait(false);
        }
        catch (AbortScenario)
        {
            // The diagnostic that stopped the scenario is already recorded.
        }
        catch (Exception error) when (!cancellationToken.IsCancellationRequested)
        {
            run.Add("provider.unexpected", "provider", $"Threw {error.GetType().Name}.");
        }
        finally
        {
            await run.CleanUpAsync().ConfigureAwait(false);
        }

        cancellationToken.ThrowIfCancellationRequested();
        return new(run.Found);
    }

    private sealed class AbortScenario : Exception;

    private sealed class Run(ProviderUnderTest provider, ProviderConformanceOptions options, CancellationToken token)
    {
        private readonly List<Reader> readers = [];

        public ProviderUnderTest Provider => provider;

        public ProviderConformanceOptions Options => options;

        public CancellationToken Token => token;

        public List<ConformanceDiagnostic> Found { get; } = [];

        public void Add(string code, string subject, string message) => Found.Add(new(code, subject, message));

        public AbortScenario Abort(string code, string subject, string message)
        {
            Add(code, subject, message);
            return new();
        }

        /// <summary>Bounds one provider call; a failure or hang ends the scenario.</summary>
        public async Task<T> Step<T>(string code, string member, Func<Task<T>> call)
        {
            token.ThrowIfCancellationRequested();
            try
            {
                return await call().WaitAsync(options.Timeout, token).ConfigureAwait(false);
            }
            catch (TimeoutException)
            {
                throw Abort($"{code}.timeout", member, "Did not complete in time.");
            }
            catch (Exception error) when (!token.IsCancellationRequested)
            {
                throw Abort($"{code}.failed", member, $"Threw {error.GetType().Name}.");
            }
        }

        public Task<bool> Step(string code, string member, Func<Task> call) =>
            Step(code, member, async () =>
            {
                await call().ConfigureAwait(false);
                return true;
            });

        public Task<ProviderCatalog> CatalogAsync() =>
            Step("catalog.load", "LoadCatalogAsync", () => provider.Metadata.LoadCatalogAsync(token).AsTask());

        public Task<bool> InitializeAsync() =>
            Step("lifecycle.initialize", "InitializeAsync", () => provider.Lifecycle.InitializeAsync(token));

        public Task<bool> StartAsync() => Step("lifecycle.start", "StartAsync", () => provider.Lifecycle.StartAsync(token));

        public Task<bool> StopAsync() => Step("lifecycle.stop", "StopAsync", () => provider.Lifecycle.StopAsync(token));

        public Task<bool> AdvanceAsync() => Step("lifecycle.advance", "Advance", () => provider.Advance(token));

        public void ExpectStopped()
        {
            if (provider.Health.Current.Sources.Any(s =>
                s.Connectivity != SourceConnectivity.Stopped || s.Activity != SourceActivity.Unavailable))
            {
                Add("lifecycle.health.stopped", "Current", "A stopped source does not report Stopped and Unavailable.");
            }
        }

        public void ExpectNotified(ProviderHealthSnapshot? notified)
        {
            if (notified is null || !notified.Sources.SequenceEqual(provider.Health.Current.Sources))
            {
                Add("lifecycle.health.notification", "HealthChanged", "The last notification does not match current health.");
            }
        }

        public Reader Attach()
        {
            var reader = new Reader(this);
            readers.Add(reader);
            return reader;
        }

        public async Task CleanUpAsync()
        {
            foreach (var reader in readers)
            {
                await reader.StopWaitingAsync().ConfigureAwait(false);
            }

            try
            {
                await provider.DisposeAsync().AsTask().WaitAsync(options.Timeout, CancellationToken.None).ConfigureAwait(false);
            }
            catch (Exception error)
            {
                Add("lifecycle.dispose.failed", "DisposeAsync", $"Threw {error.GetType().Name}.");
            }

            foreach (var reader in readers)
            {
                await reader.DisposeAsync().ConfigureAwait(false);
            }
        }
    }

    /// <summary>One enumeration of the report stream with at most one outstanding read.</summary>
    private sealed class Reader
    {
        private readonly Run run;
        private readonly CancellationTokenSource cancel;
        private readonly IAsyncEnumerator<IncomingReport> items;
        private Task<bool>? pending;

        public Reader(Run run)
        {
            this.run = run;
            cancel = CancellationTokenSource.CreateLinkedTokenSource(run.Token);
            items = run.Provider.Reports.ReadAsync(cancel.Token).GetAsyncEnumerator(cancel.Token);
            pending = Next();
        }

        /// <summary>Before start nothing may be produced and the stream must stay open.</summary>
        public void ExpectPending()
        {
            if (pending!.IsCompleted)
            {
                throw run.Abort("lifecycle.read.premature", "ReadAsync", "A read completed before the provider was started.");
            }
        }

        public async Task<IncomingReport> ReportAsync()
        {
            var read = pending ?? Next();
            if (!await run.Step("lifecycle.read", "ReadAsync", () => read).ConfigureAwait(false))
            {
                throw run.Abort("lifecycle.read.ended", "ReadAsync", "The stream ended while reports were expected.");
            }

            pending = null;
            return items.Current;
        }

        /// <summary>Drains already produced reports until the stream ends.</summary>
        public Task ExpectEndAsync(string code, string member) =>
            DrainAsync(code, member, "A pending read did not complete.");

        public async Task CancelAsync()
        {
            await cancel.CancelAsync().ConfigureAwait(false);
            try
            {
                await DrainAsync("cancellation.read.ignored", "ReadAsync", "Cancellation did not wake a pending read.")
                    .ConfigureAwait(false);
                run.Add("cancellation.read.completed", "ReadAsync", "A cancelled read ended the stream instead of throwing OperationCanceledException.");
            }
            catch (OperationCanceledException) when (!run.Token.IsCancellationRequested)
            {
                pending = null;
            }
        }

        public async Task StopWaitingAsync() => await cancel.CancelAsync().ConfigureAwait(false);

        public async Task DisposeAsync()
        {
            try
            {
                if (pending is not null)
                {
                    await pending.WaitAsync(run.Options.Timeout, CancellationToken.None).ConfigureAwait(false);
                }
            }
            catch (TimeoutException)
            {
                // An enumerator with a read in flight cannot be disposed. The hang is already reported.
                return;
            }
            catch (Exception)
            {
                // The read's outcome was either reported or caused by the cleanup cancellation.
            }

            try
            {
                await items.DisposeAsync().AsTask().WaitAsync(run.Options.Timeout, CancellationToken.None).ConfigureAwait(false);
            }
            catch (Exception error)
            {
                run.Add("lifecycle.read.disposeFailed", "ReadAsync", $"Disposing the stream threw {error.GetType().Name}.");
            }

            cancel.Dispose();
        }

        private Task<bool> Next() => items.MoveNextAsync().AsTask();

        private async Task DrainAsync(string code, string member, string message)
        {
            try
            {
                var deadline = Task.Delay(run.Options.Timeout, run.Options.DrainTimeProvider, run.Token);
                while (true)
                {
                    run.Token.ThrowIfCancellationRequested();
                    pending ??= Next();
                    await Task.WhenAny(pending, deadline).ConfigureAwait(false);
                    run.Token.ThrowIfCancellationRequested();
                    // Both tasks can already be complete for a synchronous producer.
                    if (deadline.IsCompleted)
                    {
                        throw run.Abort(code, member, message);
                    }

                    if (!await pending.ConfigureAwait(false))
                    {
                        return;
                    }

                    pending = null;
                }
            }
            catch (Exception error) when (error is not (AbortScenario or OperationCanceledException))
            {
                throw run.Abort("lifecycle.read.failed", "ReadAsync", $"Threw {error.GetType().Name}.");
            }
        }
    }
}
