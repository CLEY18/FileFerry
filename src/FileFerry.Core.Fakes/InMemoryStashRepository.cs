using FileFerry.Core.Domain.Paths;
using FileFerry.Core.Ports;

namespace FileFerry.Core.Fakes;

/// <summary>
/// In-memory <see cref="IStashRepository"/> for run tests (TTL-purge, restore). Read
/// order is hottest-first, same as the SQLite adapter.
/// </summary>
public sealed class InMemoryStashRepository : IStashRepository
{
    private readonly object _gate = new();
    private readonly Dictionary<(Guid Pair, string Path), StashEntry> _entries = new();
    private readonly HashSet<Guid> _retiredPairs = [];

    /// <summary>
    /// The fake's stand for the pair's stored grant: where the real storage reads the tree key
    /// from (the pair's own record at insert time). Tests map pair ids to trees here — never
    /// through the entry, which the real insert treats as an opinion.
    /// </summary>
    public Func<Guid, string> GrantOf { get; set; } = static _ => string.Empty;

    /// <inheritdoc />
    public Task AddAsync(StashEntry entry, CancellationToken ct)
    {
        lock (_gate)
        {
            // the tree key is the storage's own sentence (derived from the pair's grant);
            // whatever the writer handed is an opinion the real insert ignores
            _entries[(entry.PairId, entry.StashPath.ToString())] = entry with { TreeKey = GrantOf(entry.PairId) };
        }

        return Task.CompletedTask;
    }

    /// <inheritdoc />
    public Task<IReadOnlyList<StashEntry>> ListAsync(Guid pairId, CancellationToken ct)
    {
        lock (_gate)
        {
            // ORDER BY created_at DESC, stash_path; the list projection carries no tree
            // (the real SELECT names no tree column), only the orphan view does
            IReadOnlyList<StashEntry> list = _entries.Values
                .Where(e => e.PairId == pairId)
                .OrderByDescending(static e => e.CreatedAt)
                .ThenBy(static e => e.StashPath.ToString(), StringComparer.Ordinal)
                .Select(static e => e with { TreeKey = string.Empty })
                .ToList();
            return Task.FromResult(list);
        }
    }

    /// <inheritdoc />
    public Task RemoveAsync(Guid pairId, RelativePath stashPath, CancellationToken ct)
    {
        lock (_gate)
        {
            _entries.Remove((pairId, stashPath.ToString()));
        }

        return Task.CompletedTask;
    }

    /// <inheritdoc />
    public Task RemoveUnderAsync(Guid pairId, RelativePath stashPrefix, CancellationToken ct)
    {
        var prefix = stashPrefix.ToString();
        lock (_gate)
        {
            foreach (var key in _entries.Keys
                         .Where(k => k.Pair == pairId
                                     && (k.Path == prefix
                                         || (k.Path.Length > prefix.Length
                                             && k.Path.StartsWith(prefix + "/", StringComparison.Ordinal))))
                         .ToArray())
            {
                _entries.Remove(key);
            }
        }

        return Task.CompletedTask;
    }

    /// <summary>
    /// Simulates the pair's deletion: the configuration is gone, the copy rows are not.
    /// </summary>
    /// <param name="pairId">The retired pair.</param>
    public void RetirePair(Guid pairId)
    {
        lock (_gate)
        {
            _retiredPairs.Add(pairId);
        }
    }

    /// <inheritdoc />
    public Task<IReadOnlyList<OrphanedStashEntry>> ListOrphansAsync(CancellationToken ct)
    {
        lock (_gate)
        {
            IReadOnlyList<OrphanedStashEntry> list = _entries.Values
                .Where(e => _retiredPairs.Contains(e.PairId))
                .OrderByDescending(static e => e.CreatedAt)
                .ThenBy(static e => e.StashPath.ToString(), StringComparer.Ordinal)
                .Select(e => new OrphanedStashEntry(e.PairId, e.TreeKey, e.StashPath, e.CreatedAt))
                .ToList();
            return Task.FromResult(list);
        }
    }
}
