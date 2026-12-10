using System.Globalization;
using FileFerry.Core.Domain;
using FileFerry.Core.Ports;
using Microsoft.Data.Sqlite;

namespace FileFerry.Data.Sqlite;

/// <summary>
/// SQLite adapter for <see cref="IAppIssueLog"/> (<c>app_issues</c>): the app's problem log.
/// Every append walks the ring afterwards - age and freshest-count from
/// <see cref="IssueRetention"/> - so the table cannot outgrow the window; the row just written
/// is always the freshest and always survives its own prune.
/// </summary>
public sealed class SqliteAppIssueLog : IAppIssueLog
{
    private readonly SqliteStore _store;

    /// <summary>
    /// Create the log over the store.
    /// </summary>
    public SqliteAppIssueLog(SqliteStore store) => _store = store;

    /// <inheritdoc cref="IAppIssueLog.AppendAsync"/>
    public Task AppendAsync(AppIssue issue, CancellationToken ct) =>
        _store.Writes.RunDurableAsync(async patience =>
        {
            await using var connection = await _store.OpenAsync(patience).ConfigureAwait(false);
            await using (var insert = connection.CreateCommand())
            {
                insert.CommandText = "INSERT INTO app_issues(at, screen, message) VALUES ($at, $screen, $message);";
                insert.Parameters.AddWithValue("$at", issue.At.ToUniversalTime().ToString("o", CultureInfo.InvariantCulture));
                insert.Parameters.AddWithValue("$screen", issue.Screen);
                insert.Parameters.AddWithValue("$message", issue.Message);
                await insert.ExecuteNonQueryAsync(patience).ConfigureAwait(false);
            }

            await using (var byAge = connection.CreateCommand())
            {
                byAge.CommandText = "DELETE FROM app_issues WHERE at < $cutoff;";
                byAge.Parameters.AddWithValue("$cutoff", (issue.At - IssueRetention.IssueMaxAge).ToUniversalTime().ToString("o", CultureInfo.InvariantCulture));
                await byAge.ExecuteNonQueryAsync(patience).ConfigureAwait(false);
            }

            await using (var byCount = connection.CreateCommand())
            {
                byCount.CommandText = """
                    DELETE FROM app_issues WHERE rowid NOT IN (
                        SELECT rowid FROM app_issues ORDER BY at DESC, rowid DESC LIMIT $keep
                    );
                    """;
                byCount.Parameters.AddWithValue("$keep", IssueRetention.IssueKeep);
                await byCount.ExecuteNonQueryAsync(patience).ConfigureAwait(false);
            }
        });

    /// <inheritdoc cref="IAppIssueLog.RecentAsync"/>
    public async Task<IReadOnlyList<AppIssue>> RecentAsync(int limit, CancellationToken ct)
    {
        await using var connection = await _store.OpenAsync(ct).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT at, screen, message FROM app_issues ORDER BY at DESC, id DESC LIMIT $limit;";
        command.Parameters.AddWithValue("$limit", limit);

        var rows = new List<AppIssue>();
        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            rows.Add(new AppIssue(
                DateTimeOffset.Parse(reader.GetString(0), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind),
                reader.GetString(1),
                reader.GetString(2)));
        }

        return rows;
    }
}
