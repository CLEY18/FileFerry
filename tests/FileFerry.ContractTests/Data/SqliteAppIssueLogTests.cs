using System.Globalization;
using FileFerry.Core.Domain;
using FileFerry.Data.Sqlite;
using Microsoft.Data.Sqlite;

namespace FileFerry.ContractTests.Data;

/// <summary>
/// The app problem log over real SQLite: newest-first reads with a limit, and the ring -
/// an append sweeps what aged out and what fell past the freshest-count, never the line
/// it just wrote.
/// </summary>
[Trait("Category", "Unit")]
public sealed class SqliteAppIssueLogTests : IAsyncLifetime, IDisposable
{
    private readonly string _dbPath = Path.Combine(Path.GetTempPath(), $"fileferry-issues-{Guid.NewGuid():n}.db");
    private SqliteStore _store = null!;
    private SqliteAppIssueLog _log = null!;

    public async Task InitializeAsync()
    {
        _store = new SqliteStore(_dbPath);
        await _store.MigrateAsync(CancellationToken.None);
        _log = new SqliteAppIssueLog(_store);
    }

    public async Task DisposeAsync()
    {
        await _store.DisposeAsync();
        SqliteConnection.ClearAllPools();
        foreach (var file in Directory.GetFiles(Path.GetTempPath(), Path.GetFileName(_dbPath) + "*"))
        {
            try
            {
                File.Delete(file);
            }
            catch (IOException)
            {
                // a temp file the OS still holds is not worth failing the suite
            }
        }
    }

    /// <summary>
    /// No-op implementation (cleanup happens in <see cref="DisposeAsync"/>).
    /// </summary>
    public void Dispose()
    {
    }

    [Fact]
    public async Task Append_ThenRecent_NewestFirst_WithLimit()
    {
        var now = DateTimeOffset.UtcNow;
        await _log.AppendAsync(new AppIssue(now.AddMinutes(-2), "PairList", "second"), CancellationToken.None);
        await _log.AppendAsync(new AppIssue(now, "Settings", "third"), CancellationToken.None);
        await _log.AppendAsync(new AppIssue(now.AddMinutes(-4), "Log", "first"), CancellationToken.None);

        var recent = await _log.RecentAsync(2, CancellationToken.None);

        Assert.Equal(2, recent.Count);
        Assert.Equal("third", recent[0].Message);
        Assert.Equal("second", recent[1].Message);
        Assert.Equal("Settings", recent[0].Screen);
    }

    [Fact]
    public async Task Append_PrunesAgedIssues_KeepsFreshOnes()
    {
        var now = DateTimeOffset.UtcNow;
        await _log.AppendAsync(new AppIssue(now - IssueRetention.IssueMaxAge - TimeSpan.FromDays(1), "Old", "expired"), CancellationToken.None);

        // the expired row sits in the table until the next write sweeps the ring
        await _log.AppendAsync(new AppIssue(now - IssueRetention.IssueMaxAge + TimeSpan.FromDays(4), "Keep", "inside the window"), CancellationToken.None);
        await _log.AppendAsync(new AppIssue(now, "Fresh", "today"), CancellationToken.None);

        var recent = await _log.RecentAsync(100, CancellationToken.None);

        Assert.DoesNotContain(recent, static i => i.Message == "expired");
        Assert.Contains(recent, static i => i.Message == "inside the window");
        Assert.Contains(recent, static i => i.Message == "today");
    }

    [Fact]
    public async Task Append_KeepsOnlyTheFreshestWindow_EvenTheNewLineSurvives()
    {
        var now = DateTimeOffset.UtcNow;
        for (var i = 0; i < IssueRetention.IssueKeep + 51; i++)
        {
            await _log.AppendAsync(new AppIssue(now.AddSeconds(i), "Storm", $"issue-{i}"), CancellationToken.None);
        }

        Assert.Equal(IssueRetention.IssueKeep, await CountAsync());
        var recent = await _log.RecentAsync(IssueRetention.IssueKeep, CancellationToken.None);
        Assert.Equal($"issue-{IssueRetention.IssueKeep + 50}", recent[0].Message); // the newest survived its own prune
    }

    private async Task<long> CountAsync()
    {
        await using var connection = new SqliteConnection($"Data Source={_dbPath}");
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT COUNT(*) FROM app_issues;";
        return (long)(await command.ExecuteScalarAsync())!;
    }
}
