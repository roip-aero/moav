using System.Collections.Concurrent;
using System.Collections.Immutable;
using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using Moav.Application.History.Contracts;
using Moav.Application.History.Models;
using Moav.Contracts.Catalog;

namespace Moav.Infrastructure.Sqlite;

internal enum WritePoint { Parent, Child, Boundary }

public sealed partial class SqliteHistoryStore : IHistoryStore, IHistoryEvidenceWriter
{
    internal Action<WritePoint>? OnWriting { get; init; }
    private readonly ConcurrentDictionary<string, byte> pending = new(StringComparer.Ordinal);

    private static void Bind(SqliteCommand command, params object?[] values)
    {
        for (int i = 0; i < values.Length; i++)
        {
            command.Parameters[i].Value = values[i] ?? DBNull.Value;
        }
    }

    private static SqliteCommand Query(SqliteTransaction tx, string sql, params (string Name, object? Value)[] args)
    {
        var command = Prepare(tx, sql, [.. args.Select(a => a.Name)]);
        foreach (var arg in args)
        {
            command.Parameters[arg.Name].Value = arg.Value ?? DBNull.Value;
        }
        return command;
    }

    private static string? Manifest(SqliteTransaction tx, string revision)
    {
        using var command = Query(tx, "SELECT manifest FROM catalogs WHERE revision=$r", ("$r", revision));
        return command.ExecuteScalar() as string;
    }

    private static CatalogManifest? Catalog(SqliteTransaction tx, string revision) =>
        Manifest(tx, revision) is string json ? JsonSerializer.Deserialize<CatalogManifest>(json) : null;

    public Task<CatalogManifest?> GetCatalogAsync(string revision, CancellationToken cancellationToken) =>
        ReadAsync(tx => Catalog(tx, revision), cancellationToken);

    public Task SaveCatalogAsync(CatalogManifest catalog, CancellationToken cancellationToken) =>
        WriteAsync(tx =>
        {
            if (catalog.Schemas is null)
            {
                throw new ArgumentException("Include schema definitions.", nameof(catalog));
            }
            // Gateway startup saves the active manifest, including on rollback to an existing revision.
            using var activate = Query(tx, "UPDATE storage SET active_revision=$r", ("$r", catalog.Revision));
            activate.ExecuteNonQuery();
            string json = JsonSerializer.Serialize(catalog);
            if (Manifest(tx, catalog.Revision) is string previous)
            {
                if (!JsonElement.DeepEquals(JsonElement.Parse(previous), JsonElement.Parse(json)))
                {
                    throw new InvalidOperationException("Revision already has different definitions.");
                }
                return 0;
            }
            using var insert = Query(tx, "INSERT INTO catalogs VALUES($r,$json)", ("$r", catalog.Revision), ("$json", json));
            return insert.ExecuteNonQuery();
        }, cancellationToken);

    private static StoragePosition Position(string lineage, long order) => new(lineage, order.ToString(CultureInfo.InvariantCulture));

    public Task<StoragePosition> WriteBatchAsync(ImmutableArray<AcceptedOccurrence> batch, CancellationToken cancellationToken) =>
        WriteBatchAsync(batch, [], cancellationToken);

    public async Task<StoragePosition> WriteBatchAsync(ImmutableArray<AcceptedOccurrence> batch,
        ImmutableArray<RecordingGap> gaps, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (batch.IsEmpty)
        {
            return gaps.IsEmpty
                ? await GetPositionAsync(cancellationToken).ConfigureAwait(false)
                : await WriteAsync(tx =>
                {
                    foreach (var gap in gaps)
                    {
                        InsertGap(tx, gap);
                    }
                    return Boundary(tx);
                }, cancellationToken, append: true).ConfigureAwait(false);
        }
        // The port has no batch ID. Fingerprint the ordered contents so a changed retry
        // still reaches the unique observation-reference check, while its identity is retained.
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        foreach (var item in batch)
        {
            cancellationToken.ThrowIfCancellationRequested();
            hash.AppendData(JsonSerializer.SerializeToUtf8Bytes(item));
        }
        var digest = hash.GetHashAndReset();
        var streams = new HashSet<Stream>();
        var result = await WriteAsync(tx => Append(tx, batch, gaps, digest, streams, cancellationToken), cancellationToken, append: true).ConfigureAwait(false);
        foreach (var stream in streams)
        {
            // Only committed rows are remembered.
            knownStreams.TryAdd(stream, 0);
        }
        foreach (var item in batch)
        {
            pending.TryRemove(item.Report.ObservationRef, out _);
        }
        return result;
    }

    private sealed record Stream(string Provider, string? Entity, string Signal, string Report, bool OwnSource);

    // Spares the writer a lookup per signal row. Rows in streams are never removed.
    private readonly ConcurrentDictionary<Stream, byte> knownStreams = new();

    // Access is serialized by the writer. Match the actual stored document because
    // retention can remove an inactive revision and allow its name to be reused.
    private string? cachedManifest;
    private CatalogManifest? cachedCatalog;

    private CatalogManifest WritingCatalog(SqliteTransaction tx, string revision)
    {
        string json = Manifest(tx, revision) ?? throw new InvalidOperationException("Missing revision.");
        if (cachedManifest != json)
        {
            cachedCatalog = JsonSerializer.Deserialize<CatalogManifest>(json) ?? throw new InvalidOperationException("Missing revision.");
            cachedManifest = json;
        }
        return cachedCatalog!;
    }

    private StoragePosition Append(SqliteTransaction tx, ImmutableArray<AcceptedOccurrence> batch,
        ImmutableArray<RecordingGap> gaps, byte[] digest, HashSet<Stream> streams, CancellationToken token)
    {
        var current = Boundary(tx);
        using var retry = Query(tx, "SELECT last_position FROM batches WHERE digest=$digest", ("$digest", digest));
        if (retry.ExecuteScalar() is long committed)
        {
            return Position(current.Lineage, committed);
        }
        // A retried batch committed its gaps with it, so they follow the check above.
        foreach (var gap in gaps)
        {
            InsertGap(tx, gap);
        }
        long order = long.Parse(current.Token, CultureInfo.InvariantCulture);
        using var identity = Prepare(tx, "INSERT INTO identities VALUES($ref,$p) ON CONFLICT(ref) DO NOTHING", "$ref", "$p");
        using var parent = Prepare(tx, """
            INSERT INTO reports VALUES($p,$provider,$entity,$report,$revision,$version,$session,$id,
                $gateway,$seq,$source,$received,$data,$validity,$flags,$generation)
            """, "$p", "$provider", "$entity", "$report", "$revision", "$version", "$session", "$id",
                "$gateway", "$seq", "$source", "$received", "$data", "$validity", "$flags", "$generation");
        using var child = Prepare(tx, """
            INSERT INTO signals VALUES($p,$ordinal,$provider,$entity,$signal,$source,$received,$effective,$value,$availability,$flags)
            """, "$p", "$ordinal", "$provider", "$entity", "$signal", "$source", "$received", "$effective", "$value", "$availability", "$flags");
        using var route = Prepare(tx, """
            INSERT INTO streams SELECT $provider,$entity,$signal,$report,$own WHERE NOT EXISTS(SELECT 1 FROM streams
                WHERE provider=$provider AND signal=$signal AND entity IS $entity AND report=$report AND own_source=$own)
            """, "$provider", "$entity", "$signal", "$report", "$own");
        var catalogs = new Dictionary<string, CatalogManifest>(StringComparer.Ordinal);
        var definitions = new Dictionary<(string Revision, string Provider, string Report, int Version), HashSet<string>>();
        foreach (var item in batch)
        {
            token.ThrowIfCancellationRequested();
            var r = item.Report;
            var key = (r.CatalogRevision, r.ProviderId, r.ReportId, r.SchemaVersion);
            if (!definitions.TryGetValue(key, out var ids))
            {
                if (!catalogs.TryGetValue(r.CatalogRevision, out var catalog))
                {
                    catalog = WritingCatalog(tx, r.CatalogRevision);
                    catalogs.Add(r.CatalogRevision, catalog);
                }
                var descriptor = catalog.Reports.SingleOrDefault(d => d.ProviderId == r.ProviderId && d.Id == r.ReportId);
                if (descriptor?.SchemaVersion != r.SchemaVersion || !catalog.Schemas!.Any(s => s.SchemaId == descriptor.SchemaId && s.Version == r.SchemaVersion))
                {
                    throw new InvalidOperationException("Missing report schema.");
                }
                ids = catalog.Signals.Where(s => s.ProviderId == r.ProviderId && s.ReportId == r.ReportId).Select(s => s.Id).ToHashSet(StringComparer.Ordinal);
                definitions.Add(key, ids);
            }
            if (item.Signals.Length != ids.Count || item.Signals.Any(s => !ids.Contains(s.SignalId)))
            {
                throw new ArgumentException("Expected every declared signal.", nameof(batch));
            }
            order = checked(order + 1);
            Bind(identity, r.ObservationRef, order);
            if (identity.ExecuteNonQuery() != 1)
            {
                throw new ArgumentException("Reused observation reference.", nameof(batch));
            }
            Bind(parent, order, r.ProviderId, r.EntityId, r.ReportId, r.CatalogRevision, r.SchemaVersion, r.SourceSessionId, r.ObservationId,
                r.GatewaySessionId, r.IngestionSequence, r.SourceTimestamp?.UtcTicks, r.ReceivedTimestamp.UtcTicks, r.Data.GetRawText(),
                (int)r.Validity, (int)r.Flags, item.SyntheticSessionGeneration);
            parent.ExecuteNonQuery();
            OnWriting?.Invoke(WritePoint.Parent);
            int ordinal = 0;
            foreach (var s in item.Signals)
            {
                token.ThrowIfCancellationRequested();
                // AcceptedOccurrence guarantees the parent's origin and receipt time, which signal reads rely on.
                var stream = new Stream(s.ProviderId, s.EntityId, s.SignalId, r.ReportId, s.SourceTimestamp != r.SourceTimestamp);
                if (!knownStreams.ContainsKey(stream) && streams.Add(stream))
                {
                    Bind(route, stream.Provider, stream.Entity, stream.Signal, stream.Report, stream.OwnSource);
                    route.ExecuteNonQuery();
                }
                Bind(child, order, ordinal++, s.ProviderId, s.EntityId, s.SignalId, s.SourceTimestamp?.UtcTicks, s.ReceivedTimestamp.UtcTicks,
                    s.EffectiveTimestamp.UtcTicks, s.Value?.GetRawText(), (int)s.Availability, (int)s.Flags);
                child.ExecuteNonQuery();
                OnWriting?.Invoke(WritePoint.Child);
            }
        }
        using var record = Query(tx, "INSERT INTO batches VALUES($digest,$p)", ("$digest", digest), ("$p", order));
        record.ExecuteNonQuery();
        OnWriting?.Invoke(WritePoint.Boundary);
        using var advance = Query(tx, "UPDATE storage SET high=$p", ("$p", order));
        advance.ExecuteNonQuery();
        return Position(current.Lineage, order);
    }
}
