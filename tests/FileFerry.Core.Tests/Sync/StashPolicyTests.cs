using FileFerry.Core.Domain.Paths;
using FileFerry.Core.Sync;

namespace FileFerry.Core.Tests.Sync;

/// <summary>
/// The stamp folder is the buffer's uniqueness and the purge's unit — a second is too coarse:
/// two deletions of one path inside it would stack on the same slot and the later copy would
/// silently overwrite the earlier backup.
/// </summary>
[Trait("Category", "Unit")]
public sealed class StashPolicyTests
{
    [Fact]
    public void StashDestination_TwoWritesInsideOneSecond_Differ()
    {
        var stash = new StashPolicy(new StashPolicyOptions());
        var path = RelativePath.Parse("docs/a.txt");
        var first = new DateTimeOffset(2026, 12, 10, 19, 31, 0, 100, TimeSpan.Zero);
        var second = first + TimeSpan.FromMilliseconds(400);

        Assert.NotEqual(stash.StashDestination(path, first), stash.StashDestination(path, second));
    }

    /// <summary>
    /// The other face: the same instant stays one deterministic slot — callers plan against
    /// the clock's value and a later write must land exactly where the plan said.
    /// </summary>
    [Fact]
    public void StashDestination_SamePathSameInstant_OneSlot()
    {
        var stash = new StashPolicy(new StashPolicyOptions());
        var path = RelativePath.Parse("docs/a.txt");
        var now = new DateTimeOffset(2026, 12, 10, 19, 31, 0, 100, TimeSpan.Zero);

        Assert.Equal(stash.StashDestination(path, now), stash.StashDestination(path, now));
    }
}
