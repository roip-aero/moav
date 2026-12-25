using System.Collections.Immutable;
using Moav.Application.History.Models;
using Moav.Contracts.Catalog;

namespace Moav.Application.History.Contracts;

public interface IHistoryWriter
{
    /// <summary>Atomically append whole occurrences in input order and return the new high-water mark.
    /// Save referenced catalogs first. Reject unresolved revisions or schemas with InvalidOperationException,
    /// and incomplete signal sets or reused observation references with ArgumentException.</summary>
    Task<StoragePosition> WriteBatchAsync(ImmutableArray<AcceptedOccurrence> batch, CancellationToken cancellationToken);
}

/// <summary>A writer that can commit loss evidence in the same transaction as a batch.</summary>
public interface IHistoryEvidenceWriter : IHistoryWriter
{
    /// <summary>Atomically append the occurrences and the gaps. Either may be empty.</summary>
    Task<StoragePosition> WriteBatchAsync(ImmutableArray<AcceptedOccurrence> batch, ImmutableArray<RecordingGap> gaps,
        CancellationToken cancellationToken);
}

public interface IHistoryRecovery
{
    Task<StoragePosition> GetPositionAsync(CancellationToken cancellationToken);
    Task<RecoveryPage> RecoverAsync(RecoveryRequest request, CancellationToken cancellationToken);
}

public interface IHistoryMaintenance
{
    /// <summary>Monotonic deletion counter for coordinating separate raw and coverage snapshots.</summary>
    Task<long> GetRetentionGenerationAsync(CancellationToken cancellationToken) => Task.FromResult(0L);

    Task<RetentionResult> ApplyRetentionAsync(RetentionRequest request, CancellationToken cancellationToken);
}

public interface IHistoryParents
{
    Task SetPendingAsync(string observationRef, bool pending, CancellationToken cancellationToken);
    /// <summary>SQLite remembers the 4096 highest expired positions. Older references
    /// become unknown and their batch retry fingerprints may be discarded.</summary>
    Task<ParentResult> LookupParentAsync(string observationRef, CancellationToken cancellationToken);
}

public interface IHistoryCoverage
{
    Task<HistoryCoverage> GetCoverageAsync(ReceiptInterval interval, CancellationToken cancellationToken);
    Task RecordLifecycleAsync(RecorderMarker marker, CancellationToken cancellationToken);
    Task RecordLossAsync(RecordingGap gap, CancellationToken cancellationToken);
}

public interface IHistoryRestoration
{
    /// <summary>Replay retained occurrences in commit order. The caller checks compatibility against the active catalog.</summary>
    Task<RecoveryPage> ReadRestorationAsync(RecoveryRequest request, CancellationToken cancellationToken);
}

public interface IHistoryCatalog
{
    Task SaveCatalogAsync(CatalogManifest catalog, CancellationToken cancellationToken);
    Task<CatalogManifest?> GetCatalogAsync(string revision, CancellationToken cancellationToken);
}

public interface IHistoryStore : IHistoryWriter, IHistoryRecovery, IHistoryReader, IHistoryMaintenance,
    IHistoryParents, IHistoryCoverage, IHistoryRestoration, IHistoryCatalog;
