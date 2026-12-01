using FileFerry.Core.Domain;
using FileFerry.Core.Domain.Paths;
using FileFerry.Core.Ports;

namespace FileFerry.Core.Sync;

/// <summary>
/// Evidence hatch: before DiffEngine, backfills <see cref="FileSnapshot.ContentHash"/> wherever the
/// "same content?" decision hangs on bare size: a file on both sides with equal size but no strong
/// evidence — or a legacy baseline row without ETag/hash. Only a narrow candidate set is hashed
/// (both sides, same size), never the whole tree. Determinism is intact: this is IO through
/// ports, with no hidden state.
/// </summary>
internal static class EvidenceHatch
{
    /// <summary>
    /// Rename-window ceiling: a same-size window wider than this is a coincidence of sizes,
    /// not a rename shape — proving it could only cost downloads, never yield a move.
    /// </summary>
    private const int MaxRenameWindowRows = 50;

    /// <summary>
    /// Server downloads the rename pass may spend per run. The pass runs exactly once per run
    /// (the hatch itself is called once per run), so the pass-local counter is the run's budget.
    /// </summary>
    private const int MaxRenameHashesPerRun = 100;

    /// <summary>
    /// Add hash evidence to the side snapshots; returns updated lists (inputs are not mutated).
    /// A read/hash failure on a candidate leaves it without evidence (DiffEngine then yields a
    /// conservative KeepBoth conflict — safer than a silent merge).
    /// </summary>
    /// <param name="local">Local side — reads candidate files for hashing.</param>
    /// <param name="remote">Remote side — reads the remote halves of candidates.</param>
    /// <param name="hasher">Hash provider (the same algorithm as in the baseline cache).</param>
    /// <param name="localScan">Local-scan snapshot of the run — one half of the candidate set.</param>
    /// <param name="remoteScan">Remote-scan snapshot — the other half of the candidate set.</param>
    /// <param name="baseline">The baseline (evidence cache).</param>
    /// <param name="root">The pair's remote root — coordinates for remote port calls.</param>
    /// <param name="ct">Cancels the in-flight read/hash IO.</param>
    public static async Task<(IReadOnlyList<FileSnapshot> Local, IReadOnlyList<FileSnapshot> Remote, IReadOnlyList<FileSnapshot> Baseline)> HatchAsync(
        ILocalFileSystem local,
        IWritableRemoteStore remote,
        IHashProvider hasher,
        IReadOnlyList<FileSnapshot> localScan,
        IReadOnlyList<FileSnapshot> remoteScan,
        IReadOnlyList<FileSnapshot> baseline,
        RemotePath root,
        CancellationToken ct)
    {
        // folded scans, never a strict dictionary: a listing may carry the same name in two Unicode
        // spellings and the hatch runs on the same scans the planner folds
        var remoteIdx = SnapshotIndex.From(remoteScan);
        var baselineIdx = SnapshotIndex.From(baseline);
        var localPatch = new Dictionary<RelativePath, FileSnapshot>();
        var remotePatch = new Dictionary<RelativePath, FileSnapshot>();

        foreach (var l in localScan)
        {
            if (l.IsDirectory
                || !remoteIdx.TryGetValue(l.Path, out var r) || r.IsDirectory
                || l.Size != r.Size)
            {
                continue; // different sizes need no evidence — the diff is unambiguous anyway
            }

            baselineIdx.TryGetValue(l.Path, out var b);
            var silentMergeAtStake = b is null && !l.SameByStrongEvidence(r); // would "merge silently" on bare size
            var legacyRowAtStake = b is not null && b.ETag is null && b.ContentHash is null; // legacy row

            if (!silentMergeAtStake && !legacyRowAtStake)
            {
                continue;
            }

            var localHash = await HashLocalAsync(local, hasher, l.Path, ct).ConfigureAwait(false);
            var remoteHash = r.ContentHash
                ?? await HashRemoteAsync(remote, hasher, root.Combine(l.Path), ct).ConfigureAwait(false);

            if (localHash is null || remoteHash is null)
            {
                continue; // don't buffer half of the evidence — let the planner give a conservative conflict
            }

            localPatch[l.Path] = l with { ContentHash = localHash };
            remotePatch[r.Path] = r with { ContentHash = remoteHash };
        }

        var baselinePatch = await HatchRenameShapesAsync(
            local, remote, hasher, localScan, remoteIdx, baseline, baselineIdx, localPatch, remotePatch, root, ct)
            .ConfigureAwait(false);

        return (Apply(localScan, localPatch), Apply(remoteScan, remotePatch), Apply(baseline, baselinePatch));
    }

    /// <summary>
    /// Rename-shape pass: the device has no evidence vocabulary of its own — a renamed file
    /// arrives as a fresh path carrying nothing, while its old row still holds the server's tag
    /// and the server still holds the bytes. Pair those shapes inside same-size windows (nothing
    /// is read that no rename could explain), hash the new device file and the server's old file,
    /// and give both rows a shared content proof — the move rule then moves instead of deleting
    /// and re-uploading. When the hashes disagree the rename was really an edit, and the patched
    /// evidence only makes future comparisons cheaper. Returns the patched baseline (rows whose
    /// server file was hashed gain its hash; the planner matches on it).
    /// The pass is bounded twice: a window wider than <see cref="MaxRenameWindowRows"/> is a
    /// coincidence of sizes rather than a rename shape, and the whole pass stays inside
    /// <see cref="MaxRenameHashesPerRun"/> server downloads per run — a rename missed for lack of
    /// budget degrades to the honest add-plus-delete, while an unbounded pass would let a
    /// degenerate same-size tree turn one scan into a download storm.
    /// </summary>
    private static async Task<Dictionary<RelativePath, FileSnapshot>> HatchRenameShapesAsync(
        ILocalFileSystem local,
        IWritableRemoteStore remote,
        IHashProvider hasher,
        IReadOnlyList<FileSnapshot> localScan,
        IReadOnlyDictionary<RelativePath, FileSnapshot> remoteIdx,
        IReadOnlyList<FileSnapshot> baseline,
        IReadOnlyDictionary<RelativePath, FileSnapshot> baselineIdx,
        Dictionary<RelativePath, FileSnapshot> localPatch,
        Dictionary<RelativePath, FileSnapshot> remotePatch,
        RemotePath root,
        CancellationToken ct)
    {
        var localIdx = SnapshotIndex.From(localScan);
        var baselinePatch = new Dictionary<RelativePath, FileSnapshot>();

        // stale sources: gone from the device, untouched on the server, tagged but never hashed
        var sourcesBySize = baseline
            .Where(static b0 => !b0.IsDirectory && b0.ETag is not null && b0.ContentHash is null)
            .Where(b0 => !localIdx.TryGetValue(b0.Path, out var l0) || l0.IsDirectory)
            .Where(b0 => remoteIdx.TryGetValue(b0.Path, out var r0) && !r0.IsDirectory && r0.SameContentAs(b0))
            .GroupBy(static b0 => b0.Size)
            .ToDictionary(static g => g.Key, static g => g.ToList());

        if (sourcesBySize.Count == 0)
        {
            return baselinePatch;
        }

        var remoteHashBudget = MaxRenameHashesPerRun;
        foreach (var candidate in localScan)
        {
            ct.ThrowIfCancellationRequested();
            if (candidate.IsDirectory
                || candidate.ETag is not null || candidate.ContentHash is not null
                || baselineIdx.ContainsKey(candidate.Path)
                || !sourcesBySize.TryGetValue(candidate.Size, out var window)
                || window.Count > MaxRenameWindowRows)
            {
                continue; // not a fresh unproven device row inside a rename window — and a window
                          // over the ceiling is a size coincidence, so the candidate plans as an add
            }

            var candidateHash = localPatch.TryGetValue(candidate.Path, out var patchedCandidate)
                ? patchedCandidate.ContentHash
                : await HashLocalAsync(local, hasher, candidate.Path, ct).ConfigureAwait(false);
            if (candidateHash is null)
            {
                continue; // unreadable — the row stays without evidence and plans as an ordinary add
            }

            localPatch[candidate.Path] = candidate with { ContentHash = candidateHash };
            foreach (var source in window)
            {
                if (!remotePatch.TryGetValue(source.Path, out var hashed))
                {
                    if (remoteHashBudget == 0)
                    {
                        break; // the run's rename budget is spent: what stays unproven degrades
                               // to the planner's honest add-plus-delete, never to a stall
                    }

                    remoteHashBudget--;
                    var sourceHash = await HashRemoteAsync(remote, hasher, root.Combine(source.Path), ct)
                        .ConfigureAwait(false);
                    if (sourceHash is null)
                    {
                        continue;
                    }

                    hashed = remoteIdx[source.Path] with { ContentHash = sourceHash };
                    remotePatch[source.Path] = hashed;
                }

                baselinePatch[source.Path] = source with { ContentHash = hashed.ContentHash };
            }
        }

        return baselinePatch;
    }

    private static async Task<string?> HashLocalAsync(
        ILocalFileSystem local, IHashProvider hasher, RelativePath path, CancellationToken ct)
    {
        var read = await local.ReadAsync(path, ct).ConfigureAwait(false);
        return read.IsFailure ? null : await HashAsync(read.Value, hasher, ct).ConfigureAwait(false);
    }

    private static async Task<string?> HashRemoteAsync(
        IWritableRemoteStore remote, IHashProvider hasher, RemotePath path, CancellationToken ct)
    {
        var read = await remote.ReadAsync(path, ct).ConfigureAwait(false);
        return read.IsFailure ? null : await HashAsync(read.Value, hasher, ct).ConfigureAwait(false);
    }

    private static async Task<string?> HashAsync(Stream stream, IHashProvider hasher, CancellationToken ct)
    {
        await using (stream.ConfigureAwait(false))
        {
            try
            {
                return await hasher.HashAsync(stream, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception)
            {
                return null; // rogue candidate — no evidence, not a run failure
            }
        }
    }

    private static IReadOnlyList<FileSnapshot> Apply(
        IReadOnlyList<FileSnapshot> scan, Dictionary<RelativePath, FileSnapshot> patch) =>
        patch.Count == 0 ? scan : scan.Select(s => patch.TryGetValue(s.Path, out var p) ? p : s).ToArray();
}
