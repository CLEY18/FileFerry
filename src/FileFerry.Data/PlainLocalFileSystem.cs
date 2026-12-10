using FileFerry.Core.Domain;
using FileFerry.Core.Domain.Paths;
using FileFerry.Core.Ports;

namespace FileFerry.Data;

/// <summary>
/// Plain-FS implementation of <see cref="ILocalFileSystem"/> over an ordinary directory
/// (dev machine, integration tests; Android uses <c>SafLocalFileSystem</c>). Writes are
/// tmp + rename (atomicity). Behavior is pinned by the <c>LocalFileSystemContract</c> suite.
/// </summary>
public sealed class PlainLocalFileSystem : ILocalFileSystem
{
    private readonly string _root;

    /// <summary>
    /// Create the adapter over a pair-root directory, creating it when missing.
    /// </summary>
    public PlainLocalFileSystem(string rootDirectory)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(rootDirectory);
        _root = Path.GetFullPath(rootDirectory);
        Directory.CreateDirectory(_root);
    }

    /// <inheritdoc cref="ILocalFileSystem.SnapshotAsync"/>
    public async Task<Result<IReadOnlyList<FileSnapshot>, SyncError>> SnapshotAsync(CancellationToken ct)
    {
        try
        {
            // the walk is owned here: the framework's recursive enumeration follows directory links
            // on Unix (the contract bench walked through one and reported the far side's files as
            // pair content), and the public options offer no way to forbid it
            var snapshots = new List<FileSnapshot>();
            var pending = new Stack<string>();
            pending.Push(_root);
            while (pending.Count > 0)
            {
                ct.ThrowIfCancellationRequested(); // a checkpoint per directory: a deep tree stays stoppable mid-walk
                foreach (var entry in Directory.EnumerateFileSystemEntries(pending.Pop()))
                {
                    ct.ThrowIfCancellationRequested();
                    if (IsReparsePoint(entry))
                    {
                        continue; // a link is not the pair's tree: not reportable, not walkable, not an escape route
                    }

                    var attributes = File.GetAttributes(entry);
                    if ((attributes & (FileAttributes.Hidden | FileAttributes.System)) != 0)
                    {
                        continue; // the recursive overload's skip preserved: dot-entries were never pair content
                    }

                    if ((attributes & FileAttributes.Directory) != 0)
                    {
                        var relative = ToRelative(entry);
                        if (!relative.IsEmpty)
                        {
                            snapshots.Add(new FileSnapshot(relative, EntryKind.Directory, 0));
                        }

                        pending.Push(entry);
                    }
                    else
                    {
                        var info = new FileInfo(entry);
                        snapshots.Add(new FileSnapshot(
                            ToRelative(entry), EntryKind.File, info.Length, new DateTimeOffset(info.LastWriteTimeUtc, TimeSpan.Zero)));
                    }
                }
            }

            snapshots.Sort(static (a, b) => a.Path.CompareTo(b.Path));
            return Result<IReadOnlyList<FileSnapshot>, SyncError>.Success(snapshots);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw; // cancellation is not an I/O outcome — it travels on as cancellation, stack included
        }
        catch (Exception ex)
        {
            return FromException<IReadOnlyList<FileSnapshot>>(ex, _root);
        }
    }

    /// <inheritdoc cref="ILocalFileSystem.ExistsAsync"/>
    public Task<Result<bool, SyncError>> ExistsAsync(RelativePath path, CancellationToken ct)
    {
        var full = ToFull(path);
        try
        {
            return Task.FromResult(Result<bool, SyncError>.Success(
                System.IO.File.Exists(full) || Directory.Exists(full)));
        }
        catch (Exception e)
        {
            return Task.FromResult(Result<bool, SyncError>.Failure(
                SyncError.Of(ErrorKind.PermissionLost, $"Cannot probe '{path}': {e.Message}")));
        }
    }

    /// <inheritdoc cref="ILocalFileSystem.ReadAsync"/>
    public Task<Result<Stream, SyncError>> ReadAsync(RelativePath path, CancellationToken ct)
    {
        var full = ToFull(path);
        try
        {
            if (Directory.Exists(full))
            {
                return Task.FromResult(Result<Stream, SyncError>.Failure(NotFound(path)));
            }

            if (!File.Exists(full))
            {
                return Task.FromResult(Result<Stream, SyncError>.Failure(NotFound(path)));
            }

            Stream stream = new FileStream(full, FileMode.Open, FileAccess.Read, FileShare.Read, 81920, FileOptions.Asynchronous);
            return Task.FromResult(Result<Stream, SyncError>.Success(stream));
        }
        catch (Exception ex)
        {
            return Task.FromResult(FromException<Stream>(ex, full));
        }
    }

    /// <inheritdoc cref="ILocalFileSystem.WriteAsync"/>
    public async Task<Result<FileSnapshot, SyncError>> WriteAsync(RelativePath path, Stream content, CancellationToken ct)
    {
        var full = ToFull(path);
        var tmp = Path.Combine(
            Path.GetDirectoryName(full)!,
            LocalTempNames.ForPlainFile(Path.GetFileName(full)));
        try
        {
            if (Directory.Exists(full))
            {
                return Result<FileSnapshot, SyncError>.Failure(
                    SyncError.Of(ErrorKind.Conflict, $"'{path}' is a directory, not a file."));
            }

            Directory.CreateDirectory(Path.GetDirectoryName(full)!);
            await using (var target = new FileStream(tmp, FileMode.CreateNew, FileAccess.Write, FileShare.None, 81920, FileOptions.Asynchronous))
            {
                await content.CopyToAsync(target, ct).ConfigureAwait(false);
            }

            File.Move(tmp, full, overwrite: true); // atomic rename over the target (POSIX rename; SAF emulates it on Android)
            var info = new FileInfo(full);
            return Result<FileSnapshot, SyncError>.Success(new FileSnapshot(
                path, EntryKind.File, info.Length, new DateTimeOffset(info.LastWriteTimeUtc, TimeSpan.Zero)));
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            TryDelete(tmp);
            throw; // the stop button pressed: the caller must see cancellation, not a failure to retry
        }
        catch (Exception ex)
        {
            TryDelete(tmp);
            return FromException<FileSnapshot>(ex, full);
        }
    }

    /// <inheritdoc cref="ILocalFileSystem.CreateFolderAsync"/>
    public Task<Result<Ok, SyncError>> CreateFolderAsync(RelativePath path, CancellationToken ct)
    {
        var full = ToFull(path);
        try
        {
            if (File.Exists(full))
            {
                return Task.FromResult(Result<Ok, SyncError>.Failure(
                    SyncError.Of(ErrorKind.Conflict, $"'{path}' is a file, not a directory.")));
            }

            Directory.CreateDirectory(full); // idempotent
            return Task.FromResult(Result<Ok, SyncError>.Success());
        }
        catch (Exception ex)
        {
            return Task.FromResult(FromException<Ok>(ex, full));
        }
    }

    /// <inheritdoc cref="ILocalFileSystem.CopyAsync"/>
    public async Task<Result<FileSnapshot, SyncError>> CopyAsync(RelativePath from, RelativePath to, CancellationToken ct)
    {
        var fullFrom = ToFull(from);
        var fullTo = ToFull(to);
        var tmp = Path.Combine(
            Path.GetDirectoryName(fullTo)!,
            LocalTempNames.ForPlainFile(Path.GetFileName(fullTo)));
        try
        {
            if (!File.Exists(fullFrom))
            {
                return Result<FileSnapshot, SyncError>.Failure(NotFound(from));
            }

            if (Directory.Exists(fullTo))
            {
                return Result<FileSnapshot, SyncError>.Failure(
                    SyncError.Of(ErrorKind.Conflict, $"Target '{to}' is a directory."));
            }

            Directory.CreateDirectory(Path.GetDirectoryName(fullTo)!);
            // the write's shape: tmp plus rename. A stopped copy then leaves a tmp the sweep
            // can recognize — never a half file under the canonical name, unindexed and un-TTL'd.
            await using (var source = new FileStream(fullFrom, FileMode.Open, FileAccess.Read, FileShare.Read))
            await using (var target = new FileStream(tmp, FileMode.CreateNew, FileAccess.Write, FileShare.None, 81920, FileOptions.Asynchronous))
            {
                await source.CopyToAsync(target, ct).ConfigureAwait(false);
            }

            File.Move(tmp, fullTo, overwrite: true); // atomic rename over the target, same as the write
            // evidence as written: the file system stamped the copy's own mtime, the scan will show exactly it;
            // the explicit zero offset binds the proof to UTC by the text, not by the runtime's Kind convention
            var info = new FileInfo(fullTo);
            return Result<FileSnapshot, SyncError>.Success(new FileSnapshot(
                to, EntryKind.File, info.Length, new DateTimeOffset(info.LastWriteTimeUtc, TimeSpan.Zero)));
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            TryDelete(tmp); // the stop button pressed: the half copy dies, the canonical name stays clean
            throw; // same rule as the write: a stopped run is reported by the exception, never as a failure
        }
        catch (Exception ex)
        {
            TryDelete(tmp);
            return FromException<FileSnapshot>(ex, fullTo);
        }
    }

    /// <inheritdoc cref="ILocalFileSystem.MoveAsync"/>
    public Task<Result<Ok, SyncError>> MoveAsync(RelativePath from, RelativePath to, CancellationToken ct)
    {
        var fullFrom = ToFull(from);
        var fullTo = ToFull(to);
        try
        {
            if (File.Exists(fullFrom))
            {
                if (File.Exists(fullTo) || Directory.Exists(fullTo))
                {
                    return Task.FromResult(Result<Ok, SyncError>.Failure(Occupied(to)));
                }

                Directory.CreateDirectory(Path.GetDirectoryName(fullTo)!);
                File.Move(fullFrom, fullTo);
                return Task.FromResult(Result<Ok, SyncError>.Success());
            }

            if (Directory.Exists(fullFrom))
            {
                if (File.Exists(fullTo) || Directory.Exists(fullTo))
                {
                    return Task.FromResult(Result<Ok, SyncError>.Failure(Occupied(to)));
                }

                Directory.CreateDirectory(Path.GetDirectoryName(fullTo)!);
                Directory.Move(fullFrom, fullTo);
                return Task.FromResult(Result<Ok, SyncError>.Success());
            }

            return Task.FromResult(Result<Ok, SyncError>.Failure(NotFound(from)));
        }
        catch (Exception ex)
        {
            return Task.FromResult(FromException<Ok>(ex, fullTo));
        }
    }

    /// <inheritdoc cref="ILocalFileSystem.DeleteAsync"/>
    public Task<Result<Ok, SyncError>> DeleteAsync(RelativePath path, CancellationToken ct)
    {
        var full = ToFull(path);
        try
        {
            if (File.Exists(full))
            {
                File.Delete(full);
                return Task.FromResult(Result<Ok, SyncError>.Success());
            }

            if (path.IsEmpty || !Directory.Exists(full))
            {
                return Task.FromResult(Result<Ok, SyncError>.Failure(NotFound(path)));
            }

            Directory.Delete(full, recursive: true);
            return Task.FromResult(Result<Ok, SyncError>.Success());
        }
        catch (Exception ex)
        {
            return Task.FromResult(FromException<Ok>(ex, full));
        }
    }

    /// <summary>
    /// Absolute path with a guarantee that the relative one cannot escape the root
    /// (double defense after the value object).
    /// </summary>
    private string ToFull(RelativePath relative)
    {
        var candidate = Path.GetFullPath(Path.Combine(_root, relative.ToString()));
        if (!candidate.StartsWith(_root.EndsWith(Path.DirectorySeparatorChar) ? _root : _root + Path.DirectorySeparatorChar, StringComparison.Ordinal)
            && candidate != _root)
        {
            throw new UnauthorizedAccessException($"The path '{relative}' escapes the pair root.");
        }

        return candidate;
    }

    /// <summary>
    /// Symlink/reparse filter for the scan: a link carries the target's size and mtime, its reads
    /// leave the granted tree, and a self-referencing one turns the walk into a spiral — none of
    /// that is pair content, so every link shape (file, directory, dangling) reads as absence.
    /// </summary>
    private static bool IsReparsePoint(string path)
    {
        try
        {
            // on Unix the ReparsePoint flag never surfaces from GetAttributes (it stats through the
            // link): what names a link is its own target — lstat-based, answering for file and
            // directory links alike; the flag stays as the Windows dialect (junctions, mount points)
            return new FileInfo(path).LinkTarget is not null
                || (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0;
        }
        catch (IOException)
        {
            return true; // the target died under the scan: a broken link is still not a pair file
        }
        catch (UnauthorizedAccessException)
        {
            return true; // a link into a folder the run cannot read is exactly the escape the filter exists for
        }
    }

    /// <summary>
    /// Relative <see cref="RelativePath"/> built from an absolute path.
    /// </summary>
    private RelativePath ToRelative(string absolute) =>
        RelativePath.Parse(Path.GetRelativePath(_root, absolute).Replace(Path.DirectorySeparatorChar, '/'));

    /// <summary>
    /// Canonical "not found" failure.
    /// </summary>
    private static SyncError NotFound(RelativePath path) =>
        SyncError.Of(ErrorKind.NotFound, $"Entry '{(path.IsEmpty ? "." : path)}' not found.");

    /// <summary>
    /// Canonical "target occupied" failure.
    /// </summary>
    private static SyncError Occupied(RelativePath path) =>
        SyncError.Of(ErrorKind.Conflict, $"The target '{path}' already exists.");

    /// <summary>
    /// Maps an FS exception onto the <see cref="ErrorKind"/> category (expected outcomes go
    /// through Result, never exceptions). Public so the contract suite can pin the categories
    /// on the shapes a dev bench cannot reproduce naturally: the file that vanished between the
    /// check and the open, the disk full on each platform's own dialect. Cancellation never
    /// enters here as a category: the callers above rethrow it while the token is the run's —
    /// it must not come back dressed as a retryable failure.
    /// </summary>
    public static SyncError ErrorFor(Exception ex, string path) => ex switch
    {
        UnauthorizedAccessException => SyncError.Of(ErrorKind.PermissionLost, $"No access to '{path}'.", ex),
        // the file torn away between the existence check and the open: the run must see the
        // absence it can react to (re-plan), not an anonymous Unknown
        FileNotFoundException => SyncError.Of(ErrorKind.NotFound, $"Entry '{path}' not found.", ex),
        IOException io when IsStorageFull(io) => SyncError.Of(ErrorKind.StorageFull, $"Storage is full: '{path}'.", io),
        IOException io => SyncError.Of(ErrorKind.LocalIo, $"I/O error for '{path}'.", io),
        _ => SyncError.Of(ErrorKind.Unknown, $"Unexpected FS error for '{path}'.", ex),
    };

    /// <summary>
    /// The full-disk dialects: Windows speaks HRESULT (ERROR_DISK_FULL 112, ERROR_HANDLE_DISK_FULL 39),
    /// POSIX hands the raw errno ENOSPC (28) in the HResult, and a wrapped translation can lose the
    /// code and keep only the message. A full disk left anonymous is a LocalIo that retries forever.
    /// </summary>
    private static bool IsStorageFull(IOException io) =>
        (io.HResult & 0xFFFF) is 112 or 39 or 28 // 0x80070070 / 0x80070027 / bare errno 28 (and its 0x8007001C form)
        || io.Message.Contains("No space left on device", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Failure result from an FS exception via <see cref="ErrorFor"/>.
    /// </summary>
    private static Result<TValue, SyncError> FromException<TValue>(Exception ex, string path) =>
        Result<TValue, SyncError>.Failure(ErrorFor(ex, path));

    /// <summary>
    /// Best effort to clean up the tmp file after a failed write.
    /// </summary>
    private static void TryDelete(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch (IOException)
        {
            // the tmp file stays behind — better than masking the failure's root cause
        }
    }
}
