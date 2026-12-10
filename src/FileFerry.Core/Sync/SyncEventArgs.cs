namespace FileFerry.Core.Sync;

/// <summary>
/// The wire vocabulary of journal arguments: the keys and values producers
/// (<see cref="SyncRun"/>) write into <see cref="Domain.SyncEvent.Args"/> and readers
/// (<see cref="EventPhrases"/>, <see cref="ConflictEvents"/>) match on them - one home, so
/// the two sides can never spell the same word apart. The values persist (event arguments
/// travel to SQLite verbatim): stored runs are read through these spellings forever, so
/// extend by addition and never rewrite.
/// </summary>
public static class SyncEventArgs
{
    /// <summary>Number of operations/steps an event summarizes; rendered as the phrase's count.</summary>
    public const string Count = "count";

    /// <summary>The raw "what" behind an event (a diagnostic line, a refusal reason).</summary>
    public const string Detail = "detail";

    /// <summary>Failed stage name (<see cref="EventPhrases.FailLabels"/>); builds the "EventFail{label}" key.</summary>
    public const string Label = "label";

    /// <summary><see cref="ConflictKind"/> name carried by a conflict row; builds its phrase key.</summary>
    public const string Conflict = "conflict";

    /// <summary>Side the resolution took effect on: <see cref="Local"/> or <see cref="Server"/>.</summary>
    public const string Side = "side";

    /// <summary>Folderness marker of a conflict note; its value is <see cref="FolderMarker"/>.</summary>
    public const string Folder = "folder";

    /// <summary>Folder action that closed a conflict: <see cref="Rename"/> or <see cref="Delete"/>.</summary>
    public const string Action = "action";

    /// <summary>The device side.</summary>
    public const string Local = "local";

    /// <summary>The Nextcloud side.</summary>
    public const string Server = "server";

    /// <summary>A folder conflict closed by renaming one side.</summary>
    public const string Rename = "rename";

    /// <summary>A folder conflict closed by deleting one side (through the stash buffer).</summary>
    public const string Delete = "delete";

    /// <summary>Marker of a folder-conflict note: the row offers its four folder actions.</summary>
    public const string FolderMarker = "1";

    /// <summary>
    /// The journal's word for where the resolution took effect: a folder action carries its side
    /// in its name; a file resolution keeps the side whose version stays. A new
    /// <see cref="FolderAction"/> without its word fails loudly here - the vocabulary must be
    /// taught before the journal starts guessing.
    /// </summary>
    public static string SideOf(FolderAction? folder, KeepSide? keepSide)
    {
        if (folder is null)
        {
            return keepSide == KeepSide.Local ? Local : Server;
        }

        return folder.Value switch
        {
            FolderAction.RenameLocal or FolderAction.DeleteLocal => Local,
            FolderAction.RenameServer or FolderAction.DeleteServer => Server,
            _ => throw new ArgumentOutOfRangeException(nameof(folder), folder, "a new folder action has no journal word yet"),
        };
    }

    /// <summary>The journal's word for the folder action that closed the conflict; files carry none.</summary>
    public static string? ActionOf(FolderAction? folder)
    {
        if (folder is null)
        {
            return null;
        }

        return folder.Value switch
        {
            FolderAction.RenameServer or FolderAction.RenameLocal => Rename,
            FolderAction.DeleteServer or FolderAction.DeleteLocal => Delete,
            _ => throw new ArgumentOutOfRangeException(nameof(folder), folder, "a new folder action has no journal word yet"),
        };
    }
}
