using FileFerry.App.Services;

namespace FileFerry.App;

/// <summary>
/// SAF door of <see cref="IFolderGrants"/>: hands the platform the same uri and flags
/// <c>MainActivity</c> took at pick time. A release for a grant that is not (or no longer)
/// held answers silently in Android's books - and if a ROM disagrees loudly, an unreachable
/// tree is exactly what the caller asked for, so nothing escapes the release. The platform
/// may keep a residue row without read/write bits after a release; the app's own
/// <c>PersistedUriPermissions</c> - the door every later open walks through - already
/// stopped listing the tree, which is what "released" means here.
/// </summary>
public sealed class AndroidFolderGrants : IFolderGrants
{
    /// <inheritdoc />
    public void Release(string treeUri)
    {
        if (string.IsNullOrWhiteSpace(treeUri))
        {
            return; // the empty key is the shape of "no folder chosen", not of an access to retire
        }

        var resolver = Android.App.Application.Context.ContentResolver;
        var uri = Android.Net.Uri.Parse(treeUri);
        if (resolver is null || uri is null)
        {
            return; // no resolver or an unparseable address: there is nothing this platform can retire
        }

        try
        {
            resolver.ReleasePersistableUriPermission(
                uri,
                Android.Content.ActivityFlags.GrantReadUriPermission
                | Android.Content.ActivityFlags.GrantWriteUriPermission);
        }
        catch (Exception ex)
        {
            // a broken or already-gone grant is the wanted end state; the release must not
            // turn the deletion it documents into a crash - but the platform's protest belongs
            // in the log, silence here would hide a release that never happened
            Android.Util.Log.WriteLine(Android.Util.LogPriority.Warn, "FileFerry", "grant release failed: " + ex.GetType().Name);
        }
    }

    /// <inheritdoc />
    public int ReleaseUnclaimed(IReadOnlyCollection<string> claimedTreeUris)
    {
        var held = Android.App.Application.Context.ContentResolver?.PersistedUriPermissions;
        if (held is null)
        {
            return 0; // no resolver: nothing listed, nothing to retire
        }

        var released = 0;
        foreach (var permission in held)
        {
            // the count is the log's whole sentence: a tree address is a folder the user
            // once named, and personal paths do not belong in the log
            if (permission.Uri?.ToString() is not { } treeUri
                || claimedTreeUris.Contains(treeUri, StringComparer.Ordinal))
            {
                continue; // still vouched for by a live pair
            }

            Release(treeUri);
            released++;
        }

        if (released > 0)
        {
            Android.Util.Log.WriteLine(
                Android.Util.LogPriority.Info, "FileFerry", $"folder grants reconciled: released={released}");
        }

        return released;
    }
}
