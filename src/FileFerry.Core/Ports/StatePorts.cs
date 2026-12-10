using FileFerry.Core.Domain;

namespace FileFerry.Core.Ports;

/// <summary>
/// Persistence of sync state (SQLite in Data): pair baseline, operation write-ahead journal, run journal.
/// There is no ambient transaction: each method is atomic on the storage's single writer, and
/// ordering keeps the invariant "baseline only for applied ops" — journal first, projection after.
/// </summary>
public interface ISyncStateRepository
{
    /// <summary>
    /// Load the pair's baseline (empty list if no runs happened yet); paths are unique —
    /// the storage keys rows by (pair, path).
    /// </summary>
    Task<IReadOnlyList<FileSnapshot>> LoadBaselineAsync(Guid pairId, CancellationToken ct);

    /// <summary>
    /// Fully replace the pair's baseline (one transaction of its own, written only after the
    /// operations it projects have been stamped Applied in the journal).
    /// </summary>
    /// <param name="pairId">Baseline table key — every row of this pair is replaced.</param>
    /// <param name="baseline">New full snapshot of the last shared state.</param>
    /// <param name="ct">Cannot revoke this record: a projection is written with the storage's
    /// own patience — applied work must never lose its projection to a stop button.</param>
    Task ReplaceBaselineAsync(Guid pairId, IReadOnlyList<FileSnapshot> baseline, CancellationToken ct);

    /// <summary>
    /// Append a write-ahead-journal record (Planned — before execution, Applied — after).
    /// </summary>
    /// <param name="pairId">Pair whose journal receives the row.</param>
    /// <param name="entry">Journal record; Seq comes from the executor (the plan's 1-based index)
    /// and upserts by (pair, Seq).</param>
    /// <param name="ct">Cannot revoke this record: a journal stamp documents work already done
    /// or honestly attempted, so the storage completes it with its own patience.</param>
    Task AppendJournalAsync(Guid pairId, JournalEntry entry, CancellationToken ct);

    /// <summary>
    /// Append the whole plan of a run as one write: stamping a thousand-entry plan must cost
    /// one transaction, not a thousand storage syncs before the first operation moves a byte.
    /// </summary>
    /// <param name="pairId">Pair whose journal receives the rows.</param>
    /// <param name="entries">Journal records to stamp; the executor assigns Seq and Planned.</param>
    /// <param name="ct">Cannot revoke these records: the same patience as <see cref="AppendJournalAsync"/>.</param>
    Task AppendJournalBatchAsync(Guid pairId, IReadOnlyList<JournalEntry> entries, CancellationToken ct);

    /// <summary>
    /// All live write-ahead-journal records of the pair in Seq order (resume contract): the executor
    /// skips <see cref="JournalState.Applied"/> and repeats Planned — handlers are idempotent.
    /// </summary>
    Task<IReadOnlyList<JournalEntry>> LoadJournalAsync(Guid pairId, CancellationToken ct);

    /// <summary>
    /// Fold executed/unneeded records after a run completes successfully. The fold is a record
    /// of what already happened: the caller's token cannot interrupt it — the storage finishes
    /// with its own patience even after the run itself was stopped.
    /// </summary>
    Task ClearJournalAsync(Guid pairId, CancellationToken ct);

    /// <summary>
    /// Write/update the run's summary with events. Presentation data: the engine
    /// degrades a rejected write, so a run's outcome never depends on this row surviving.
    /// </summary>
    Task SaveRunLogAsync(SyncRunLog runLog, CancellationToken ct);

    /// <summary>
    /// The pair's latest <paramref name="limit"/> run logs (the journal screen).
    /// </summary>
    Task<IReadOnlyList<SyncRunLog>> RecentRunsAsync(Guid pairId, int limit, CancellationToken ct);
}

/// <summary>
/// CRUD of configuration aggregates (accounts/folder_pairs tables in Data).
/// </summary>
/// <typeparam name="TEntity">Aggregate (<see cref="Account"/> or <see cref="FolderPair"/>).</typeparam>
public interface IRepository<TEntity>
{
    /// <summary>
    /// All aggregates (in creation order).
    /// </summary>
    Task<IReadOnlyList<TEntity>> ListAsync(CancellationToken ct);

    /// <summary>
    /// Find by identifier; <see langword="null"/> if absent.
    /// </summary>
    Task<TEntity?> FindAsync(Guid id, CancellationToken ct);

    /// <summary>
    /// Insert or update (save-or-update by Id).
    /// </summary>
    Task SaveAsync(TEntity entity, CancellationToken ct);

    /// <summary>
    /// Delete by identifier (missing — no-op).
    /// </summary>
    Task DeleteAsync(Guid id, CancellationToken ct);
}

/// <summary>
/// Account repository (no tokens — metadata + TokenRef only).
/// </summary>
public interface IAccountRepository : IRepository<Account>
{
}

/// <summary>
/// Folder-pair repository (the pair keys the run lock and its baseline — invariant).
/// </summary>
public interface IFolderPairRepository : IRepository<FolderPair>
{
}
