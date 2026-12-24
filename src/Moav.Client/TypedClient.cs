using System.Runtime.CompilerServices;
using System.Text.Json;
using Moav.Client.Internal;
using Moav.Contracts.Catalog;
using Moav.Contracts.History;
using Moav.Contracts.Identity;
using Moav.Contracts.Observations;
using Moav.Contracts.Quality;
using Moav.Contracts.Serialization;
using Moav.Contracts.Subscriptions;

namespace Moav.Client;

public partial interface ICommunicationClient
{
    /// <summary>
    /// Reads the authoritative current value of one signal as <typeparamref name="T"/>, after checking the descriptor's
    /// type and schema identity and version.
    /// </summary>
    /// <exception cref="MoavValidationException">The payload does not represent the declared type.</exception>
    Task<TypedSignalReading<T>> ReadSignalAsync<T>(StreamKey stream, SignalContract<T> contract, CancellationToken cancellationToken = default);

    /// <summary>Reads the authoritative current report as <typeparamref name="T"/> after full schema validation.</summary>
    /// <exception cref="MoavValidationException">The report violates its schema or cannot be deserialized.</exception>
    Task<TypedReportReading<T>> ReadReportAsync<T>(ReportKey stream, ReportContract<T> contract, CancellationToken cancellationToken = default);

    /// <summary>Verifies the descriptor, then subscribes to one signal as <typeparamref name="T"/>.</summary>
    /// <exception cref="MoavCompatibilityException">The type or schema differs from the contract.</exception>
    Task<ITypedSubscription<TypedSignalReading<T>>> SubscribeSignalAsync<T>(StreamKey stream, SignalContract<T> contract, SignalSubscriptionOptions? options = null, CancellationToken cancellationToken = default);

    /// <summary>Verifies the schema, then subscribes to one report as <typeparamref name="T"/>.</summary>
    /// <exception cref="MoavCompatibilityException">The schema differs from the contract.</exception>
    Task<ITypedSubscription<TypedReport<T>>> SubscribeReportAsync<T>(ReportKey stream, ReportContract<T> contract, RecoveryOptions? recovery = null, CancellationToken cancellationToken = default);
}

public sealed partial class CommunicationClient
{
    /// <inheritdoc />
    public async Task<TypedSignalReading<T>> ReadSignalAsync<T>(StreamKey stream, SignalContract<T> contract, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(contract);
        var verified = await VerifyAsync(stream, contract, cancellationToken).ConfigureAwait(false);
        if (verified.Mismatch is { } mismatch)
        {
            return new(stream, mismatch, null, null, null);
        }

        var result = await QueryCurrentSignalsAsync([stream], cancellationToken).ConfigureAwait(false);
        var state = result.Items[0];
        return verified.Covers(state.Latest, state.LastValid)
            ? Reading(stream, contract, verified.Signal!, state.Latest, state.LastValid)
            : new(stream, TypedReadOutcome.SchemaMismatch, null, null, null);
    }

    /// <inheritdoc />
    public async Task<TypedReportReading<T>> ReadReportAsync<T>(ReportKey stream, ReportContract<T> contract, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(contract);
        var verified = await VerifyAsync(stream, contract.Schema, cancellationToken).ConfigureAwait(false);
        if (verified is null)
        {
            return new(stream, TypedReadOutcome.SchemaMismatch, null);
        }

        var result = await QueryCurrentReportsAsync([stream], cancellationToken).ConfigureAwait(false);
        if (result.Items[0].Latest is not { } latest)
        {
            return new(stream, TypedReadOutcome.Unavailable, null);
        }

        return latest.CatalogRevision != verified.Revision || latest.SchemaVersion != contract.Schema.Version
            ? new(stream, TypedReadOutcome.SchemaMismatch, null)
            : new(stream, TypedReadOutcome.Value, Typed(stream, contract, verified, latest));
    }

    /// <inheritdoc />
    public async Task<ITypedSubscription<TypedSignalReading<T>>> SubscribeSignalAsync<T>(StreamKey stream, SignalContract<T> contract, SignalSubscriptionOptions? options = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(contract);
        var verified = await VerifyAsync(stream, contract, cancellationToken).ConfigureAwait(false);
        if (verified.Mismatch is { } mismatch)
        {
            throw new MoavCompatibilityException($"Signal '{stream.Id}' does not fit the contract: {mismatch}.");
        }

        var handle = await SubscribeSignalsAsync([stream], options, cancellationToken).ConfigureAwait(false);
        return new TypedSignalSubscription<T>(this, handle, stream, contract, verified);
    }

    /// <inheritdoc />
    public async Task<ITypedSubscription<TypedReport<T>>> SubscribeReportAsync<T>(ReportKey stream, ReportContract<T> contract, RecoveryOptions? recovery = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(contract);
        var verified = await VerifyAsync(stream, contract.Schema, cancellationToken).ConfigureAwait(false)
            ?? throw new MoavCompatibilityException(
                $"Report '{stream.ReportId}' does not have schema '{contract.Schema.SchemaId}' version {contract.Schema.Version}.");
        var request = new SubscribeReportsRequest(string.Empty, [stream]);
        var handle = await SubscribeReportsAsync(request, recovery ?? new(), cancellationToken).ConfigureAwait(false);
        return new TypedReportSubscription<T>(this, handle, stream, contract, verified);
    }

    private async Task<VerifiedSignal> VerifyAsync<T>(StreamKey stream, SignalContract<T> contract, CancellationToken cancellationToken)
    {
        var catalog = await GetCatalogAsync(false, cancellationToken).ConfigureAwait(false);
        var signal = catalog.Signals.FirstOrDefault(s => s.ProviderId == stream.ProviderId && s.Id == stream.Id)
            ?? throw new MoavCompatibilityException($"Signal '{stream.Id}' of '{stream.ProviderId}' is not in the catalog.");
        if (signal.ValueType != contract.Type.ValueType)
        {
            return new(catalog.Revision, signal, TypedReadOutcome.TypeMismatch);
        }

        var fits = catalog.Reports.Any(r => r.ProviderId == signal.ProviderId && r.Id == signal.ReportId
            && r.SchemaId == contract.Schema.SchemaId && r.SchemaVersion == contract.Schema.Version);
        return new(catalog.Revision, signal, fits ? null : TypedReadOutcome.SchemaMismatch);
    }

    /// <summary>Null when the report's schema identity or version differs from <paramref name="expected"/>.</summary>
    private async Task<VerifiedReport?> VerifyAsync(ReportKey stream, SchemaReference expected, CancellationToken cancellationToken)
    {
        var catalog = await GetCatalogAsync(false, cancellationToken).ConfigureAwait(false);
        var report = catalog.Reports.FirstOrDefault(r => r.ProviderId == stream.ProviderId && r.Id == stream.ReportId)
            ?? throw new MoavCompatibilityException($"Report '{stream.ReportId}' of '{stream.ProviderId}' is not in the catalog.");
        if (report.SchemaId != expected.SchemaId || report.SchemaVersion != expected.Version)
        {
            return null;
        }

        var schema = await GetSchemaAsync(expected.SchemaId, expected.Version, catalog.Revision, cancellationToken).ConfigureAwait(false);
        return new(catalog.Revision, schema, [.. catalog.Signals.Where(s => s.ProviderId == report.ProviderId && s.ReportId == report.Id)]);
    }

    private static TypedSignalReading<T> Reading<T>(StreamKey stream, SignalContract<T> contract, SignalDescriptor descriptor, SignalObservation? latest, SignalObservation? lastValid)
    {
        TypedSample<T> Sample(SignalObservation observation)
        {
            if (observation.Validity != Validity.Valid || observation.Value is not { } element
                || !ObservationValidator.Matches(descriptor, element) || !contract.Type.TryRead(element, out var value))
            {
                throw new MoavValidationException($"The value of signal '{stream.Id}' does not represent its declared type.");
            }

            return new(value, observation.SourceTimestamp, observation.ReceivedTimestamp);
        }

        var outcome = latest?.Availability switch
        {
            null => TypedReadOutcome.Unavailable,
            Availability.Present => TypedReadOutcome.Value,
            Availability.Null => TypedReadOutcome.Null,
            _ => TypedReadOutcome.Absent,
        };
        var current = outcome == TypedReadOutcome.Value ? Sample(latest!) : null;
        return new(stream, outcome, latest, current, lastValid is null ? current : Sample(lastValid));
    }

    private static TypedReport<T> Typed<T>(ReportKey stream, ReportContract<T> contract, VerifiedReport verified, ReportObservation observation)
    {
        if (observation.SchemaVersion != contract.Schema.Version)
        {
            throw new MoavCompatibilityException($"Report '{stream.ReportId}' arrived with schema version {observation.SchemaVersion}.");
        }

        Validate(observation, verified.Schema, verified.Signals);
        try
        {
            var value = observation.Data.Deserialize<T>(contract.SerializerOptions ?? MoavJson.Options)
                ?? throw new MoavValidationException($"Report '{stream.ReportId}' deserialized to null.");
            return new(stream, value, observation);
        }
        catch (JsonException ex)
        {
            throw new MoavValidationException($"Report '{stream.ReportId}' cannot be read as {typeof(T).Name}.", ex);
        }
    }

    private sealed record VerifiedSignal(string Revision, SignalDescriptor? Signal, TypedReadOutcome? Mismatch)
    {
        public bool Covers(SignalObservation? latest, SignalObservation? lastValid) =>
            (latest is null || latest.CatalogRevision == Revision)
            && (lastValid is null || lastValid.CatalogRevision == Revision);
    }

    private sealed record VerifiedReport(string Revision, SchemaDescriptor Schema, IReadOnlyList<SignalDescriptor> Signals);

    private sealed class TypedSignalSubscription<T>(
        CommunicationClient client, ISignalSubscription handle, StreamKey stream, SignalContract<T> contract, VerifiedSignal initial)
        : ITypedSubscription<TypedSignalReading<T>>
    {
        private VerifiedSignal verified = initial;

        public SubscriptionStatus Status => handle.Status;

        public Exception? Failure => handle.Failure;

        public Task Completion => handle.Completion;

        public RecoveryOutcome? LastRecovery => handle.LastRecovery;

        public ValueTask DisposeAsync() => handle.DisposeAsync();

        public async Task<IReadOnlyList<TypedSignalReading<T>>> ReadSnapshotAsync(CancellationToken cancellationToken = default)
        {
            var states = handle.Snapshot?.States ?? [];
            return await ConvertAsync(states.Select(s => (s.Latest, s.LastValid)).ToArray(), cancellationToken).ConfigureAwait(false);
        }

        public async IAsyncEnumerable<IReadOnlyList<TypedSignalReading<T>>> ReadAllAsync([EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            await foreach (var batch in handle.ReadAllAsync(cancellationToken).ConfigureAwait(false))
            {
                yield return await ConvertAsync(
                    batch.Observations.Select(o => ((SignalObservation?)o, (SignalObservation?)null)).ToArray(), cancellationToken).ConfigureAwait(false);
            }
        }

        private async Task<IReadOnlyList<TypedSignalReading<T>>> ConvertAsync(
            (SignalObservation? Latest, SignalObservation? LastValid)[] items, CancellationToken cancellationToken)
        {
            try
            {
                var result = new List<TypedSignalReading<T>>(items.Length);
                foreach (var (latest, lastValid) in items)
                {
                    // A reconnect may have brought another catalog: verify the contract again before trusting it.
                    if (!verified.Covers(latest, lastValid))
                    {
                        var next = await client.VerifyAsync(stream, contract, cancellationToken).ConfigureAwait(false);
                        if (next.Mismatch is { } mismatch)
                        {
                            throw new MoavCompatibilityException($"Signal '{stream.Id}' no longer fits the contract: {mismatch}.");
                        }

                        if (!next.Covers(latest, lastValid))
                        {
                            throw new MoavCompatibilityException($"Signal '{stream.Id}' has an unverified catalog revision.");
                        }

                        verified = next;
                    }

                    result.Add(Reading(stream, contract, verified.Signal!, latest, lastValid));
                }

                return result;
            }
            catch (Exception error) when (error is MoavValidationException or MoavCompatibilityException)
            {
                await handle.DisposeAsync().ConfigureAwait(false);
                throw;
            }
        }
    }

    private sealed class TypedReportSubscription<T>(
        CommunicationClient client, IReportSubscription handle, ReportKey stream, ReportContract<T> contract, VerifiedReport initial)
        : ITypedSubscription<TypedReport<T>>
    {
        private VerifiedReport verified = initial;

        public SubscriptionStatus Status => handle.Status;

        public Exception? Failure => handle.Failure;

        public Task Completion => handle.Completion;

        public RecoveryOutcome? LastRecovery => handle.LastRecovery;

        public ValueTask DisposeAsync() => handle.DisposeAsync();

        public Task<IReadOnlyList<TypedReport<T>>> ReadSnapshotAsync(CancellationToken cancellationToken = default) =>
            ConvertAsync([.. (handle.Snapshot?.States ?? []).Select(s => s.Latest).OfType<ReportObservation>()], cancellationToken);

        public async IAsyncEnumerable<IReadOnlyList<TypedReport<T>>> ReadAllAsync([EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            await foreach (var batch in handle.ReadAllAsync(cancellationToken).ConfigureAwait(false))
            {
                yield return await ConvertAsync(batch.Observations, cancellationToken).ConfigureAwait(false);
            }
        }

        private async Task<IReadOnlyList<TypedReport<T>>> ConvertAsync(IReadOnlyList<ReportObservation> items, CancellationToken cancellationToken)
        {
            try
            {
                var result = new List<TypedReport<T>>(items.Count);
                foreach (var observation in items)
                {
                    if (observation.CatalogRevision != verified.Revision)
                    {
                        var next = await client.VerifyAsync(stream, contract.Schema, cancellationToken).ConfigureAwait(false)
                            ?? throw new MoavCompatibilityException($"Report '{stream.ReportId}' no longer has the contract's schema.");
                        if (next.Revision != observation.CatalogRevision)
                        {
                            throw new MoavCompatibilityException($"Report '{stream.ReportId}' has an unverified catalog revision.");
                        }

                        verified = next;
                    }

                    result.Add(Typed(stream, contract, verified, observation));
                }

                return result;
            }
            catch (Exception error) when (error is MoavValidationException or MoavCompatibilityException)
            {
                await handle.DisposeAsync().ConfigureAwait(false);
                throw;
            }
        }
    }
}
