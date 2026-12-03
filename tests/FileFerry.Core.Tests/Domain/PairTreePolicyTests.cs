using FileFerry.Core.Domain;

namespace FileFerry.Core.Tests.Domain;

/// <summary>
/// The v1 cardinality rule: one local tree is one pair's. A twin would share the deletion
/// buffer and drive one tree from two baselines - the wizard door is what this policy guards.
/// </summary>
[Trait("Category", "Unit")]
public sealed class PairTreePolicyTests
{
    private static FolderPair Pair(Guid id, string treeKey) =>
        new(id, Guid.NewGuid(), $"/sync/{id:N}", treeKey, $"P{id:N}", SyncSchedule.Every15Minutes,
            ConflictStrategy.KeepBoth, Paused: false, WifiOnly: true);

    [Fact]
    public void Tree_TakenByAnotherPair_Is_Refused()
    {
        var taken = PairTreePolicy.TreeTaken([Pair(Guid.NewGuid(), "content://tree/Docs")], "content://tree/Docs");
        Assert.True(taken);
    }

    [Fact]
    public void Tree_Free_For_A_New_Pair_And_For_Other_Trees()
    {
        var existing = Pair(Guid.NewGuid(), "content://tree/Docs");

        Assert.False(PairTreePolicy.TreeTaken([existing], "content://tree/Photos"));
        Assert.False(PairTreePolicy.TreeTaken([], "content://tree/Docs"));
    }

    [Fact]
    public void Rebind_Sees_His_Own_Tree_As_Free()
    {
        var existing = Pair(Guid.NewGuid(), "content://tree/Docs");

        Assert.False(PairTreePolicy.TreeTaken([existing], "content://tree/Docs", existing.Id));
        Assert.True(PairTreePolicy.TreeTaken([existing], "content://tree/Docs", Guid.NewGuid()));
    }

    [Fact]
    public void Matching_Is_Ordinal_Not_Cultural()
    {
        var taken = PairTreePolicy.TreeTaken([Pair(Guid.NewGuid(), "content://tree/DOCS")], "content://tree/Docs");

        Assert.False(taken); // the URI is opaque: case is part of its identity
    }
}
