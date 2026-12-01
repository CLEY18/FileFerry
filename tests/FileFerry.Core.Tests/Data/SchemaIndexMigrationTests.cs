using FileFerry.Data.Sqlite;

namespace FileFerry.Core.Tests.Data;

/// <summary>
/// The store grows two indexes over the queries the screens run every resume: the recent-runs list
/// (sync_log by pair, newest first) and the orphan sweep (stash_meta by created_at). The migration
/// must also land on an existing old-schema database - a device upgrading, not a lab creating.
/// </summary>
[Trait("Category", "Unit")]
public sealed class SchemaIndexMigrationTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("ff-idx-").FullName;

    /// <summary>
    /// A fresh database carries both indexes after migration.
    /// </summary>
    [Fact]
    public async Task FreshDatabase_CarriesTheRunLogAndStashIndexes()
    {
        var store = new SqliteStore(Path.Combine(_dir, "fresh.db"));
        await store.MigrateAsync(CancellationToken.None);

        var names = await IndexedNamesAsync(store);
        Assert.Contains("idx_sync_log_pair", names);
        Assert.Contains("idx_stash_meta_created", names);
    }

    /// <summary>
    /// The upgrade path: a database that stopped at the last version before the indexes gains
    /// exactly the missing step - the old tables untouched, the stamp moved forward.
    /// </summary>
    [Fact]
    public async Task OldDatabase_UpgradesThroughTheIndexMigration()
    {
        var path = Path.Combine(_dir, "old.db");

        // build the pre-index schema the way a real device has it: apply every migration except
        // the newest one, stamping the versions by hand
        await using (var raw = new Microsoft.Data.Sqlite.SqliteConnection($"Data Source={path}"))
        {
            await raw.OpenAsync();
            await ExecAsync(raw, Schema.VersionTableSql);
            var legacy = Schema.Migrations.Take(Schema.Migrations.Count - 1).ToList();
            for (var i = 0; i < legacy.Count; i++)
            {
                foreach (var statement in legacy[i].Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                {
                    await ExecAsync(raw, statement);
                }

                await ExecAsync(raw, $"INSERT INTO schema_version(version) VALUES ({i + 1});");
            }
        }

        var store = new SqliteStore(path);
        await store.MigrateAsync(CancellationToken.None);

        var names = await IndexedNamesAsync(store);
        Assert.Contains("idx_sync_log_pair", names);
        Assert.Contains("idx_stash_meta_created", names);

        await using (var connection = await store.OpenAsync(CancellationToken.None))
        await using (var command = connection.CreateCommand())
        {
            command.CommandText = "SELECT MAX(version) FROM schema_version;";
            Assert.Equal(Schema.Migrations.Count, Convert.ToInt32(await command.ExecuteScalarAsync()));
        }
    }

    private static async Task ExecAsync(Microsoft.Data.Sqlite.SqliteConnection connection, string sql)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        await command.ExecuteNonQueryAsync();
    }

    private static async Task<List<string>> IndexedNamesAsync(SqliteStore store)
    {
        var names = new List<string>();
        await using var connection = await store.OpenAsync(CancellationToken.None);
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT name FROM sqlite_master WHERE type = 'index';";
        await using var reader = await command.ExecuteReaderAsync();
        while (await reader.ReadAsync())
        {
            names.Add(reader.GetString(0));
        }

        return names;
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
