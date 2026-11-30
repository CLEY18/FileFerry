namespace FileFerry.App.Services;

/// <summary>
/// The held folder access outlives the database rows: SAF grants survive reboots on purpose,
/// so a deleted pair or a signed-out account must take the retained access with them -
/// otherwise the chosen folder stays reachable to the app until the app itself goes away.
/// Releasing a tree another pair still uses would blind the survivor: the caller checks
/// what remains before asking for the release, the adapter only obeys and forgets.
/// </summary>
public interface IFolderGrants
{
    /// <summary>
    /// Retire the persisted access to a tree. A grant the platform no longer holds is exactly
    /// the wanted state - the call never fails on it.
    /// </summary>
    /// <param name="treeUri">The stored tree address (the pair's <c>LocalTreeKey</c>).</param>
    void Release(string treeUri);

    /// <summary>
    /// Retire every persisted access that none of the named trees claims: a grant can only be
    /// justified by a pair that picked its folder, and a boot is the moment to gather what no
    /// pair vouches for - deletions that predate the release, picks abandoned mid-wizard.
    /// </summary>
    /// <param name="claimedTreeUris">Tree addresses the remaining pairs name.</param>
    /// <returns>How many accesses were retired.</returns>
    int ReleaseUnclaimed(IReadOnlyCollection<string> claimedTreeUris);
}
