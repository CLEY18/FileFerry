using FileFerry.Data.Sqlite;

namespace FileFerry.Core.Tests.Data;

/// <summary>
/// The store must never let one connection lock a screen out of the database. WAL exists
/// exactly so that readers walk past an in-flight writer; a shared cache inside the process
/// reintroduces table-level locks WAL removed - and a busy_timeout cannot rescue the
/// immediate SQLITE_LOCKED that shared cache answers with.
/// </summary>
[Trait("Category", "Unit")]
public sealed class SqliteStoreLockingTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("ff-db-lock-").FullName;

    /// <summary>
    /// The end-of-run shape: the purge deletes stash rows inside an open transaction while a
    /// reloaded screen reads the same table on a second connection. The screen must see the
    /// last committed picture - the same answer it would have gotten a breath earlier - not a
    /// "database table is locked" alert born from another connection's uncommitted work.
    /// </summary>
    [Fact]
    public async Task ReadWhileUncommittedWriteHoldsTheTable_SeesTheCommittedPicture()
    {
        var store = new SqliteStore(Path.Combine(_dir, "pair.db"));
        await store.MigrateAsync(CancellationToken.None);
        await using (var seed = await store.OpenAsync(CancellationToken.None))
        await using (var insert = seed.CreateCommand())
        {
            insert.CommandText =
                "INSERT INTO stash_meta(pair_id, stash_path, origin, created_at, tree_key) " +
                "VALUES ('p', 'stash/a', 'origin', '2026-01-01T00:00:00Z', 'tree');";
            await insert.ExecuteNonQueryAsync(CancellationToken.None);
        }

        await using var writer = await store.OpenAsync(CancellationToken.None);
        await using var tx = writer.BeginTransaction();
        await using (var purge = writer.CreateCommand())
        {
            purge.Transaction = tx;
            purge.CommandText = "DELETE FROM stash_meta WHERE pair_id = 'p';";
            await purge.ExecuteNonQueryAsync(CancellationToken.None); // held uncommitted: the write lock is live
        }

        await using var reader = await store.OpenAsync(CancellationToken.None);
        await using (var look = reader.CreateCommand())
        {
            look.CommandText = "SELECT COUNT(*) FROM stash_meta WHERE pair_id = 'p';";
            Assert.Equal(1L, Convert.ToInt64(await look.ExecuteScalarAsync(CancellationToken.None)));
        }

        await tx.RollbackAsync(CancellationToken.None);
    }

    /// <summary>
    /// Defense in depth: an unexpected cross-process contention should wait briefly and heal,
    /// not flash an anonymous busy error. The queue serializes writers inside the process, so
    /// any wait the timeout absorbs is a situation the queue cannot see.
    /// </summary>
    [Fact]
    public async Task EveryOpenConnectionCarriesABusyTimeout()
    {
        var store = new SqliteStore(Path.Combine(_dir, "busy.db"));
        await using var connection = await store.OpenAsync(CancellationToken.None);
        await using var command = connection.CreateCommand();
        command.CommandText = "PRAGMA busy_timeout;";
        Assert.True(Convert.ToInt64(await command.ExecuteScalarAsync(CancellationToken.None)) > 0);
    }

    public void Dispose()
    {
        try
        {
            Directory.Delete(_dir, recursive: true);
        }
        catch (IOException)
        {
            // a temp tree that outlives the test is the OS's to reclaim
        }
    }
}
