using FileFerry.Core.Domain;
using FileFerry.Core.Domain.Paths;
using FileFerry.Core.Ports;
using FileFerry.Data;

namespace FileFerry.ContractTests.Data;

/// <summary>
/// <see cref="LocalFileSystemContract"/> run on the plain-FS adapter: proves on the dev machine
/// that the in-memory fake ≟ a real file system (L substitutability).
/// </summary>
public sealed class PlainLocalFileSystemContractTests : LocalFileSystemContract, IDisposable
{
    private readonly List<string> _createdRoots = [];

    /// <summary>
    /// A fresh temporary root per test; cleaned up in <see cref="Dispose"/>.
    /// </summary>
    protected override ILocalFileSystem Create()
    {
        var root = Path.Combine(Path.GetTempPath(), "fileferry-contract", Guid.NewGuid().ToString("n"));
        _createdRoots.Add(root);
        return new PlainLocalFileSystem(root);
    }

    /// <summary>
    /// A local I/O failure is named for what it is — a device storage error. "Network" would lie in
    /// the journal and borrow the network retry story; the kind, not the message, drives the reaction.
    /// </summary>
    [Fact]
    public async Task IoError_IsLocalStorage_NotNetwork()
    {
        var fs = Create();
        await fs.WriteAsync(RelativePath.Parse("a.txt"), new MemoryStream([1]), CancellationToken.None);

        var result = await fs.CreateFolderAsync(RelativePath.Parse("a.txt/inside"), CancellationToken.None);

        Assert.True(result.IsFailure);
        Assert.Equal(ErrorKind.LocalIo, result.Error.Kind);
    }

    /// <summary>
    /// A file torn away between the existence check and the open — the honest answer is the
    /// absence (the run re-plans), not an Unknown that quarantines the journal.
    /// </summary>
    [Fact]
    public void VanishedFile_IsNotFound_NotUnknown()
    {
        Exception torn;
        try
        {
            File.OpenRead(Path.Combine(Path.GetTempPath(), $"fileferry-gone-{Guid.NewGuid():n}")).Dispose();
            throw new InvalidOperationException("the bench lied: the missing file opened");
        }
        catch (FileNotFoundException ex)
        {
            torn = ex;
        }

        Assert.Equal(ErrorKind.NotFound, PlainLocalFileSystem.ErrorFor(torn, "gone.txt").Kind);
    }

    /// <summary>
    /// Storage-full recognition speaks every platform's dialect: the Windows HRESULTs, the raw
    /// POSIX errno ENOSPC that .NET carries on Linux, and the message a wrapping translation
    /// leaves when the code is lost. A full disk named anonymous LocalIo retries forever.
    /// </summary>
    [Fact]
    public void StorageFull_IsRecognizedOnEveryPlatform()
    {
        var windows = new IOException("There is not enough space on the disk.") { HResult = unchecked((int)0x80070070) };
        var handleFull = new IOException("The handle is invalid.") { HResult = unchecked((int)0x80070027) };
        var linux = new IOException("No space left on device : '/x'") { HResult = 28 }; // the raw errno, as .NET surfaces it here
        var lostCode = new IOException("No space left on device : '/x'"); // a translation that dropped the code

        Assert.Equal(ErrorKind.StorageFull, PlainLocalFileSystem.ErrorFor(windows, "full.bin").Kind);
        Assert.Equal(ErrorKind.StorageFull, PlainLocalFileSystem.ErrorFor(handleFull, "full.bin").Kind);
        Assert.Equal(ErrorKind.StorageFull, PlainLocalFileSystem.ErrorFor(linux, "full.bin").Kind);
        Assert.Equal(ErrorKind.StorageFull, PlainLocalFileSystem.ErrorFor(lostCode, "full.bin").Kind);
    }

    /// <summary>
    /// Delete all test roots (xunit creates a new class instance for every test).
    /// </summary>
    public void Dispose()
    {
        foreach (var root in _createdRoots)
        {
            try
            {
                Directory.Delete(root, recursive: true);
            }
            catch (IOException)
            {
                // the OS removes temp directories itself; the test already did its job
            }
        }
    }
}
