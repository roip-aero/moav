using Moav.Client.Internal;
using Moav.Contracts.Catalog;
using Moav.Contracts.History;
using Moav.Contracts.Identity;
using Moav.Contracts.Observations;

namespace Moav.Client;

/// <summary>
/// A declarative catalog selection, resolved by the SDK to explicit stream keys (the gateway never receives filters).
/// Every given criterion must match.
/// </summary>
public sealed record CatalogSearch
{
    /// <summary>Case-insensitive text in the ID, display name, description, category or tags.</summary>
    public string? Text { get; init; }

    /// <summary>Originating source.</summary>
    public string? ProviderId { get; init; }

    /// <summary>Entity; selects only entity-scoped streams of it.</summary>
    public string? EntityId { get; init; }

    /// <summary>Leading category path segments.</summary>
    public IReadOnlyList<string> CategoryPath { get; init; } = [];

    /// <summary>Tags the descriptor must all carry.</summary>
    public IReadOnlyList<string> Tags { get; init; } = [];

    /// <summary>Signal value type; ignored for reports.</summary>
    public LogicalValueType? ValueType { get; init; }
}

public partial interface ICommunicationClient
{
    /// <summary>
    /// <c>POST /api/v1/current/reports/query</c>: authoritative current reports of explicit streams. Envelopes are validated;
    /// use <see cref="ValidateReportAsync"/> or a typed read for full schema validation.
    /// </summary>
    Task<CurrentReportsResult> QueryCurrentReportsAsync(IReadOnlyList<ReportKey> streams, CancellationToken cancellationToken = default);

    /// <summary>
    /// <c>GET /api/v1/schemas/{schemaId}/versions/{version}</c>, fetched on demand. With a
    /// <paramref name="catalogRevision"/> the immutable result is cached by this client; without one it is read every time.
    /// </summary>
    Task<SchemaDescriptor> GetSchemaAsync(string schemaId, int version, string? catalogRevision = null, CancellationToken cancellationToken = default);

    /// <summary>Signal descriptors of the current catalog that match <paramref name="search"/>, in catalog order.</summary>
    Task<IReadOnlyList<SignalDescriptor>> FindSignalsAsync(CatalogSearch search, CancellationToken cancellationToken = default);

    /// <summary>Report descriptors of the current catalog that match <paramref name="search"/>, in catalog order.</summary>
    Task<IReadOnlyList<ReportDescriptor>> FindReportsAsync(CatalogSearch search, CancellationToken cancellationToken = default);

    /// <summary>Explicit signal stream keys matching <paramref name="search"/>; entity-scoped signals expand per entity.</summary>
    Task<IReadOnlyList<StreamKey>> ResolveSignalStreamsAsync(CatalogSearch search, CancellationToken cancellationToken = default);

    /// <summary>Explicit report stream keys matching <paramref name="search"/>; entity-scoped reports expand per entity.</summary>
    Task<IReadOnlyList<ReportKey>> ResolveReportStreamsAsync(CatalogSearch search, CancellationToken cancellationToken = default);

    /// <summary>
    /// Strict validation: the report data against its full schema, and every declared signal value against its type.
    /// </summary>
    /// <exception cref="MoavValidationException">The data violates the schema or a declared type.</exception>
    /// <exception cref="MoavCompatibilityException">The catalog has no such report and schema version, or the schema cannot be validated.</exception>
    Task ValidateReportAsync(ReportObservation observation, CancellationToken cancellationToken = default);
}

public sealed partial class CommunicationClient
{
    private const int SchemaCacheCapacity = 128;
    private readonly Lock schemaGate = new();
    private readonly Dictionary<(string Revision, string Id, int Version), SchemaDescriptor> schemas = [];
    private readonly Queue<(string Revision, string Id, int Version)> schemaOrder = new();

    /// <inheritdoc />
    public Task<CurrentReportsResult> QueryCurrentReportsAsync(IReadOnlyList<ReportKey> streams, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(streams);
        var query = new CurrentReportsQuery(streams);
        return RestAsync(async token =>
        {
            var result = await rest.PostIdempotentAsync<CurrentReportsQuery, CurrentReportsResult>("current/reports/query", query, token).ConfigureAwait(false);
            if (string.IsNullOrWhiteSpace(result.GatewaySessionId) || result.Items.Count != query.Streams.Count)
            {
                throw new MoavConnectionException("Invalid current state session or stream count.");
            }

            var remaining = query.Streams.CountBy(stream => stream).ToDictionary();
            foreach (var state in result.Items)
            {
                if (state is null)
                {
                    throw new MoavConnectionException("Null current state.");
                }

                var key = new ReportKey(state.ProviderId, state.EntityId, state.ReportId);
                if (!remaining.TryGetValue(key, out var count) || count == 0)
                {
                    throw new MoavConnectionException($"Unexpected current state for {key}.");
                }

                remaining[key] = count - 1;
                if (state.Latest is { } latest && (latest.GatewaySessionId != result.GatewaySessionId
                    || new ReportKey(latest.ProviderId, latest.EntityId, latest.ReportId) != key))
                {
                    throw new MoavConnectionException($"Invalid observation for report '{state.ReportId}'.");
                }

                if (state.Latest is { } report && Observations.Contradiction(report) is { } signal)
                {
                    throw new MoavValidationException($"Report '{state.ReportId}' contradicts the declared type of signal '{signal}'.");
                }
            }

            return result;
        }, cancellationToken);
    }

    /// <inheritdoc />
    public Task<SchemaDescriptor> GetSchemaAsync(string schemaId, int version, string? catalogRevision = null, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(schemaId);
        ArgumentOutOfRangeException.ThrowIfLessThan(version, 1);
        return RestAsync(async token =>
        {
            if (catalogRevision is not null)
            {
                lock (schemaGate)
                {
                    if (schemas.TryGetValue((catalogRevision, schemaId, version), out var cached))
                    {
                        return cached;
                    }
                }
            }

            var path = $"schemas/{Uri.EscapeDataString(schemaId)}/versions/{version.ToString(System.Globalization.CultureInfo.InvariantCulture)}";
            var schema = await rest.GetAsync<SchemaDescriptor>(RestTransport.Query(path, ("revision", catalogRevision)), token).ConfigureAwait(false);
            if (schema.SchemaId != schemaId || schema.Version != version)
            {
                throw new MoavValidationException($"The gateway returned another schema than '{schemaId}' version {version}.");
            }

            if (catalogRevision is not null)
            {
                lock (schemaGate)
                {
                    var key = (catalogRevision, schemaId, version);
                    if (schemas.TryAdd(key, schema))
                    {
                        schemaOrder.Enqueue(key);
                        if (schemaOrder.Count > SchemaCacheCapacity)
                        {
                            schemas.Remove(schemaOrder.Dequeue());
                        }
                    }
                }
            }

            return schema;
        }, cancellationToken);
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<SignalDescriptor>> FindSignalsAsync(CatalogSearch search, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(search);
        var catalog = await GetCatalogAsync(false, cancellationToken).ConfigureAwait(false);
        return Find(catalog, search);
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<ReportDescriptor>> FindReportsAsync(CatalogSearch search, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(search);
        var catalog = await GetCatalogAsync(false, cancellationToken).ConfigureAwait(false);
        return Find(catalog, search, catalog.Reports);
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<StreamKey>> ResolveSignalStreamsAsync(CatalogSearch search, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(search);
        var catalog = await GetCatalogAsync(false, cancellationToken).ConfigureAwait(false);
        var scoped = catalog.Reports.ToDictionary(r => (r.ProviderId, r.Id), r => r.EntityScoped);
        return [.. Find(catalog, search).SelectMany(signal =>
            Entities(catalog, search, signal.ProviderId, scoped[(signal.ProviderId, signal.ReportId)])
                .Select(entity => new StreamKey(signal.ProviderId, entity, signal.Id)))];
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<ReportKey>> ResolveReportStreamsAsync(CatalogSearch search, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(search);
        var catalog = await GetCatalogAsync(false, cancellationToken).ConfigureAwait(false);
        return [.. Find(catalog, search, catalog.Reports).SelectMany(report =>
            Entities(catalog, search, report.ProviderId, report.EntityScoped)
                .Select(entity => new ReportKey(report.ProviderId, entity, report.Id)))];
    }

    /// <inheritdoc />
    public async Task ValidateReportAsync(ReportObservation observation, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(observation);
        var catalog = await GetCatalogAsync(false, cancellationToken).ConfigureAwait(false);
        var report = catalog.Reports.FirstOrDefault(r => r.ProviderId == observation.ProviderId && r.Id == observation.ReportId);
        if (report is null || report.SchemaVersion != observation.SchemaVersion)
        {
            throw new MoavCompatibilityException(
                $"The catalog has no report '{observation.ReportId}' with schema version {observation.SchemaVersion}.");
        }

        var schema = await GetSchemaAsync(report.SchemaId, report.SchemaVersion, catalog.Revision, cancellationToken).ConfigureAwait(false);
        Validate(observation, schema, catalog.Signals.Where(s => s.ProviderId == report.ProviderId && s.ReportId == report.Id));
    }

    internal static void Validate(ReportObservation observation, SchemaDescriptor schema, IEnumerable<SignalDescriptor> signals)
    {
        if (observation.Validity != Contracts.Quality.Validity.Valid)
        {
            throw new MoavValidationException($"Report '{observation.ReportId}' is marked invalid.");
        }

        if (SchemaValidator.Validate(schema.Schema, observation.Data) is { } error)
        {
            throw new MoavValidationException(
                $"Report '{observation.ReportId}' violates schema '{schema.SchemaId}' version {schema.Version} at {error}.");
        }

        if (ObservationValidator.Contradiction(observation, signals) is { } signal)
        {
            throw new MoavValidationException($"Report '{observation.ReportId}' contradicts the declared type of signal '{signal}'.");
        }
    }

    private static List<SignalDescriptor> Find(CatalogManifest catalog, CatalogSearch search) =>
        [.. catalog.Signals.Where(s => (search.ValueType is null || s.ValueType == search.ValueType)
            && (search.EntityId is null || catalog.Reports.Any(r => r.ProviderId == s.ProviderId && r.Id == s.ReportId && r.EntityScoped)
                && catalog.Entities.Any(e => e.ProviderId == s.ProviderId && e.Id == search.EntityId))
            && Selects(search, s.ProviderId, s.CategoryPath, s.Tags, [s.Id, s.DisplayName, s.Description]))];

    private static List<ReportDescriptor> Find(CatalogManifest catalog, CatalogSearch search, IEnumerable<ReportDescriptor> reports) =>
        [.. reports.Where(r => (search.EntityId is null || r.EntityScoped
                && catalog.Entities.Any(e => e.ProviderId == r.ProviderId && e.Id == search.EntityId))
            && Selects(search, r.ProviderId, r.CategoryPath, r.Tags, [r.Id, r.DisplayName, r.Description]))];

    private static bool Selects(CatalogSearch search, string providerId, IReadOnlyList<string> category, IReadOnlyList<string> tags, IReadOnlyList<string?> fields) =>
        (search.ProviderId is null || providerId == search.ProviderId)
        && category.Take(search.CategoryPath.Count).SequenceEqual(search.CategoryPath, StringComparer.Ordinal)
        && search.Tags.All(tag => tags.Contains(tag, StringComparer.Ordinal))
        && (string.IsNullOrWhiteSpace(search.Text) || fields.Concat(category).Concat(tags)
            .Any(field => field?.Contains(search.Text.Trim(), StringComparison.OrdinalIgnoreCase) == true));

    private static IEnumerable<string?> Entities(CatalogManifest catalog, CatalogSearch search, string providerId, bool scoped) =>
        !scoped
            ? [null]
            : catalog.Entities.Where(e => e.ProviderId == providerId && (search.EntityId is null || e.Id == search.EntityId))
                .Select(e => (string?)e.Id);
}
