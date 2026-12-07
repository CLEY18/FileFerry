using FileFerry.Core.Domain;
using FileFerry.Core.Ports;
using FileFerry.Core.Sync;

namespace FileFerry.App.Services;

/// <summary>
/// The outcome of a destructive pair edit; the ViewModels own only the voice that answers each.
/// </summary>
public enum PairEditResult
{
    /// <summary>The sequence applied in full.</summary>
    Done,

    /// <summary>The pair's run owns it: nothing was touched.</summary>
    Busy,

    /// <summary>The configuration vanished under the edit (deleted elsewhere): nothing was written.</summary>
    Missing,

    /// <summary>Another pair already claims the picked tree (one local tree is one pair's): nothing was touched.</summary>
    Taken,
}

/// <summary>
/// The pair's write doors behind one handle: the apply (save plus its schedule re-arm), the
/// delete and the folder rebind. Both ViewModels used to carry their own copies of these
/// sequences word for word - several copies of one orchestration are several places a fix
/// can forget. The keyed run gate is taken by the destructive doors before the first
/// mutation and held across the whole sequence: a run that owns the pair owns it until its
/// last write, and no config deletion, wipe or grant release happens under its feet. The
/// mutations are un-cancellable by design - a half-applied delete or rebind (baseline wiped,
/// old tree still stored) is the worst door.
/// </summary>
public sealed class PairEditor(
    IFolderPairRepository pairs,
    ISyncStateRepository state,
    ISyncScheduler scheduler,
    IFolderGrants grants,
    PairLockRegistry locks)
{
    /// <summary>
    /// Save the pair and let its background job answer the stored intent: a live pair earns
    /// its periodic run, a paused one is taken out of the schedule. The one orchestration
    /// every door that writes a pair walks through - the details save, the pause switches
    /// and the wizard's creation included.
    /// </summary>
    public async Task ApplyAsync(FolderPair pair, CancellationToken ct)
    {
        await pairs.SaveAsync(pair, ct);
        if (pair.Paused)
        {
            await scheduler.CancelAsync(pair.Id, ct);
        }
        else
        {
            await scheduler.ScheduleAsync(pair.Id, pair.Schedule, ct);
        }
    }
    /// <summary>
    /// Cancel the pair's jobs, delete the configuration, and retire the folder grant when this
    /// pair was the last to name the tree (files and stash remain - config-only delete).
    /// </summary>
    /// <param name="pairId">The pair the user confirmed.</param>
    public async Task<PairEditResult> DeleteAsync(Guid pairId)
    {
        var gate = locks.TryAcquire(pairId, CancellationToken.None);
        if (gate is null)
        {
            return PairEditResult.Busy;
        }

        using (gate)
        {
            var before = await pairs.ListAsync(CancellationToken.None);
            var dead = before.FirstOrDefault(p => p.Id == pairId);
            await scheduler.CancelAsync(pairId, CancellationToken.None); // cancel periodic/one-shot jobs before deleting the config
            await pairs.DeleteAsync(pairId, CancellationToken.None);
            if (dead is not null && !before.Any(p => p.Id != pairId && p.LocalTreeKey == dead.LocalTreeKey))
            {
                // the deleted pair was the last to name this folder: its retained access retires here
                grants.Release(dead.LocalTreeKey);
            }
        }

        return PairEditResult.Done;
    }

    /// <summary>
    /// Rebind the pair to a freshly picked local tree: cancel the schedule, wipe the old tree's
    /// journal and baseline (an interrupted change then means an honest rescan, never a deletion
    /// storm on the old tree's ghost), save the new tree with its schedule re-armed, and retire
    /// the old folder's grant when no twin pair still names it.
    /// </summary>
    /// <param name="pairId">The pair being rebound.</param>
    /// <param name="newTreeKey">The tree-URI the picker returned (different from the old one -
    /// the ViewModel answers "same folder" before ever calling here).</param>
    public async Task<PairEditResult> RebindAsync(Guid pairId, string newTreeKey)
    {
        var gate = locks.TryAcquire(pairId, CancellationToken.None);
        if (gate is null)
        {
            return PairEditResult.Busy;
        }

        using (gate)
        {
            var stored = await pairs.ListAsync(CancellationToken.None);
            var pair = stored.FirstOrDefault(p => p.Id == pairId);
            if (pair is null)
            {
                return PairEditResult.Missing; // deleted while the picker was open - no ghost resurrection
            }

            // the same cardinality rule the wizard door keeps: a rebind may not park a second
            // pair onto another pair's tree (the pair's own tree is its own - the VM already
            // answered "same folder" before calling here)
            if (PairTreePolicy.TreeTaken(stored, newTreeKey, pairId))
            {
                return PairEditResult.Taken;
            }

            // cancel the schedule before wiping: a periodic run must not walk into the half-changed state;
            // the save below re-arms it for a live pair only
            await scheduler.CancelAsync(pairId, CancellationToken.None);
            await state.ClearJournalAsync(pairId, CancellationToken.None); // resume records name paths of the old tree - dead operations after the rebind
            await state.ReplaceBaselineAsync(pairId, [], CancellationToken.None);
            await pairs.SaveAsync(pair with { LocalTreeKey = newTreeKey }, CancellationToken.None);
            if (!pair.Paused)
            {
                // re-arm for the new tree; a paused pair needs nothing here - the cancel
                // above stopped it and nothing scheduled it since, so the old repeat-cancel
                // branch was the same dead action done twice
                await scheduler.ScheduleAsync(pairId, pair.Schedule, CancellationToken.None);
            }

            // the old folder's retained access lost its last witness here (unless a twin pair
            // still names it - only a legacy twin can): the rebind takes the old grant with it
            if (!stored.Any(p => p.Id != pairId && p.LocalTreeKey == pair.LocalTreeKey))
            {
                grants.Release(pair.LocalTreeKey);
            }
        }

        return PairEditResult.Done;
    }
}
