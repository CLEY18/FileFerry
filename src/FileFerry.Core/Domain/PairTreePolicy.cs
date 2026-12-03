namespace FileFerry.Core.Domain;

/// <summary>
/// The product's cardinality rule over pairs: v1 lets one local tree serve exactly one pair.
/// A twin would share the deletion buffer ("FileFerry Trash" collides by year and name, the
/// first TTL purge eats the other's copy) and drive one tree from two baselines - the refusal
/// belongs to the doors that create and rebind, over this one rule.
/// </summary>
public static class PairTreePolicy
{
    /// <summary>
    /// Whether some other pair already claims this local tree. The tree URI is opaque data:
    /// matching is ordinal, case included.
    /// </summary>
    /// <param name="pairs">All stored pairs.</param>
    /// <param name="treeKey">The local tree the door is about to hand to a pair.</param>
    /// <param name="exceptPairId">Set by the rebind door: a pair may keep its own tree.</param>
    public static bool TreeTaken(IEnumerable<FolderPair> pairs, string treeKey, Guid? exceptPairId = null) =>
        pairs.Any(p => p.LocalTreeKey == treeKey && p.Id != exceptPairId);
}
