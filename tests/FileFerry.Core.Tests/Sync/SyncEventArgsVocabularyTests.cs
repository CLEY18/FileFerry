using FileFerry.Core.Sync;

namespace FileFerry.Core.Tests.Sync;

/// <summary>
/// The journal's argument vocabulary: producers and readers share one home, every action
/// learns its own word, and the persisted spellings stay frozen (stored runs are read
/// through these same words forever).
/// </summary>
[Trait("Category", "Unit")]
public sealed class SyncEventArgsVocabularyTests
{
    [Theory]
    [InlineData(FolderAction.RenameServer, "server")]
    [InlineData(FolderAction.RenameLocal, "local")]
    [InlineData(FolderAction.DeleteServer, "server")]
    [InlineData(FolderAction.DeleteLocal, "local")]
    public void EveryFolderActionNamesItsOwnSideAndWord(FolderAction folder, string side)
    {
        Assert.Equal(side, SyncEventArgs.SideOf(folder, null));
        Assert.NotNull(SyncEventArgs.ActionOf(folder));
    }

    [Fact]
    public void FolderWordsLeadToFolderPhrases_FileResolutionsToTheirOwn()
    {
        foreach (var folder in Enum.GetValues<FolderAction>())
        {
            var phrase = EventPhrases.ResolvePhrase(
                SyncEventArgs.SideOf(folder, null), SyncEventArgs.ActionOf(folder)!);
            Assert.StartsWith("EventResolvedFolder", phrase);
        }

        Assert.Equal("EventResolvedLocal", EventPhrases.ResolvePhrase(SyncEventArgs.SideOf(null, KeepSide.Local)));
        Assert.Equal("EventResolvedServer", EventPhrases.ResolvePhrase(SyncEventArgs.SideOf(null, KeepSide.Server)));
    }

    [Fact]
    public void AnActionWithoutItsWordFailsLoudly()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => SyncEventArgs.SideOf((FolderAction)99, null));
        Assert.Throws<ArgumentOutOfRangeException>(() => SyncEventArgs.ActionOf((FolderAction)99));
    }

    [Fact]
    public void PersistedSpellingsStayFrozen()
    {
        Assert.Equal("count", SyncEventArgs.Count);
        Assert.Equal("detail", SyncEventArgs.Detail);
        Assert.Equal("label", SyncEventArgs.Label);
        Assert.Equal("conflict", SyncEventArgs.Conflict);
        Assert.Equal("side", SyncEventArgs.Side);
        Assert.Equal("folder", SyncEventArgs.Folder);
        Assert.Equal("action", SyncEventArgs.Action);
        Assert.Equal("local", SyncEventArgs.Local);
        Assert.Equal("server", SyncEventArgs.Server);
        Assert.Equal("rename", SyncEventArgs.Rename);
        Assert.Equal("delete", SyncEventArgs.Delete);
        Assert.Equal("1", SyncEventArgs.FolderMarker);
    }
}
