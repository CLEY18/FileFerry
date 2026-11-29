using System.Text;
using FileFerry.Core.Domain;
using FileFerry.Core.Domain.Paths;
using FileFerry.Core.Fakes;
using FileFerry.Core.Ports;
using FileFerry.Core.Sync;
using FileFerry.Data;

namespace FileFerry.ContractTests.Data;

/// <summary>
/// The stamp folders of the deletion buffer: a protected copy lives under a per-deletion stamp
/// folder, and a purge that took the folder's last copy must take the folder too - empty stamp
/// folders are the purger's own litter, invisible to every screen. Emptiness is earned by a
/// listing (the adapters delete recursively), so this suite runs over a real file system where
/// an empty directory genuinely exists.
/// </summary>
[Trait("Category", "Contract")]
public sealed class StashStampPurgeTests : IDisposable
{
    private static readonly RelativePath Trash = RelativePath.Parse("FileFerry Trash");
    private static readonly RelativePath StampA = Trash.Combine("20261129T120000");
    private static readonly RelativePath StampB = Trash.Combine("20261129T130000");

    private readonly string _root = Path.Combine(Path.GetTempPath(), $"fileferry-stamp-{Guid.NewGuid():n}");
    private readonly MutableClock _clock = new();
    private readonly StashPolicy _policy = new(new StashPolicyOptions());
    private readonly InMemoryStashRepository _index = new();
    private readonly PlainLocalFileSystem _local;
    private readonly Guid _pair = Guid.NewGuid();

    public StashStampPurgeTests()
    {
        Directory.CreateDirectory(_root);
        _local = new PlainLocalFileSystem(_root);
    }

    [Fact]
    public async Task PurgeTakesTheLastCopy_TheStampFolderLeavesWithIt()
    {
        await SeedCopyAsync(StampA.Combine("a.txt"), minutesOld: Expired());
        await SeedCopyAsync(StampA.Combine("deep/b.txt"), minutesOld: Expired());
        await SeedCopyAsync(StampB.Combine("c.txt"), minutesOld: Fresh());

        var purged = await StashPurger.PurgeExpiredAsync(_pair, _local, _index, _policy, _clock, CancellationToken.None);

        Assert.Equal(2, purged);
        Assert.False(Directory.Exists(Path.Combine(_root, StampA.ToString()))); // the folder's last copy left - the folder leaves too
        Assert.True(Directory.Exists(Path.Combine(_root, StampB.ToString()))); // still holding a live copy: untouched
        Assert.True(File.Exists(Path.Combine(_root, StampB.ToString(), "c.txt")));
        Assert.True(Directory.Exists(Path.Combine(_root, Trash.ToString()))); // the buffer root itself is never the purger's property
        var rows = await _index.ListAsync(_pair, CancellationToken.None);
        Assert.Equal([StampB.Combine("c.txt")], rows.Select(static r => r.StashPath)); // index and tree agree
    }

    [Fact]
    public async Task PurgeOfACopyLooseInTheRoot_LeavesTheRootAlone()
    {
        // a row that names a copy straight under the buffer root (not under a stamp folder):
        // its removal must not treat the parent it shares with everything else as litter
        await SeedCopyAsync(Trash.Combine("x.txt"), minutesOld: Expired());

        var purged = await StashPurger.PurgeExpiredAsync(_pair, _local, _index, _policy, _clock, CancellationToken.None);

        Assert.Equal(1, purged);
        Assert.True(Directory.Exists(Path.Combine(_root, Trash.ToString())));
        Assert.False(File.Exists(Path.Combine(_root, Trash.ToString(), "x.txt")));
    }

    /// <summary>
    /// More than the TTL ago.
    /// </summary>
    private static double Expired() => new StashPolicyOptions().Ttl.TotalMinutes + 1;

    /// <summary>
    /// Inside the promise window.
    /// </summary>
    private static double Fresh() => 1;

    private async Task SeedCopyAsync(RelativePath copy, double minutesOld)
    {
        await _local.WriteAsync(copy, new MemoryStream(Encoding.UTF8.GetBytes("COPY")), CancellationToken.None);
        await _index.AddAsync(
            new StashEntry(_pair, copy, RelativePath.Parse("orig.txt"), _clock.UtcNow.AddMinutes(-minutesOld)),
            CancellationToken.None);
    }

    public void Dispose()
    {
        try
        {
            Directory.Delete(_root, recursive: true);
        }
        catch (IOException)
        {
            // the OS removes temp files itself
        }
    }
}
