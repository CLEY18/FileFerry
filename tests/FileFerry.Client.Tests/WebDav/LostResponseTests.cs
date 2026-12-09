using System.Net;
using FileFerry.Client.Retry;
using FileFerry.Client.WebDav;
using FileFerry.Core.Domain;
using FileFerry.Core.Domain.Paths;

namespace FileFerry.Client.Tests.WebDav;

/// <summary>
/// The applied-but-lost-response class on destructive verbs: the mutation reached the server,
/// the answer did not reach us, and the retry now looks at a world already changed. DELETE and
/// MOVE must read that verdict correctly - the MKCOL 405 precedent says an idempotent verb
/// counts the desired end state as success, and MOVE asks the ground once.
/// </summary>
[Trait("Category", "Unit")]
public sealed class LostResponseTests : IDisposable
{
    private readonly FakeDavServer _server = new();

    public void Dispose() => _server.Dispose();

    private RetryingRemoteStore Retrying() =>
        new(
            _server.CreateStore(),
            new RetryPolicyOptions
            {
                BaseDelay = TimeSpan.FromMilliseconds(10),
                MaxDelay = TimeSpan.FromMilliseconds(20),
                MaxTotalDelay = TimeSpan.FromMilliseconds(1000),
            },
            new TaskDelay());

    [Fact]
    public async Task Delete_AppliedButAnswerLost_RetrySeesGoneAndAnswersSuccess()
    {
        await _server.CreateStore().WriteAsync(RemotePath.Parse("gone.txt"), new MemoryStream([1]), CancellationToken.None);
        _server.LoseResponseForPath = "gone.txt";

        var deleted = await Retrying().DeleteAsync(RemotePath.Parse("gone.txt"), CancellationToken.None);

        Assert.Null(_server.LoseResponseForPath); // the one-shot was spent - the wire really broke once
        Assert.Equal(2, _server.RequestLog.Count(static e =>
            e.Contains("DELETE", StringComparison.Ordinal) && e.Contains("gone.txt", StringComparison.Ordinal))); // exactly one retry, no storm
        Assert.True(deleted.IsSuccess, deleted.IsFailure ? deleted.Error.Message : "deleted");
        var listed = await _server.CreateStore().ListAsync(RemotePath.Root, CancellationToken.None);
        Assert.DoesNotContain(listed.Value, static e => e.Path.ToString() == "gone.txt");
    }

    [Fact]
    public async Task Move_AppliedButAnswerLost_RetryProbesTheGroundAndAnswersSuccess()
    {
        await _server.CreateStore().WriteAsync(RemotePath.Parse("old.txt"), new MemoryStream([2]), CancellationToken.None);
        _server.LoseResponseForPath = "old.txt"; // the fake loses the answer to the MOVE from this path

        var moved = await Retrying().MoveAsync(RemotePath.Parse("old.txt"), RemotePath.Parse("new.txt"), CancellationToken.None);

        Assert.True(moved.IsSuccess, moved.IsFailure ? moved.Error.Message : "moved");
        var listed = await _server.CreateStore().ListAsync(RemotePath.Root, CancellationToken.None);
        Assert.Contains(listed.Value, static e => e.Path.ToString() == "new.txt");
        Assert.DoesNotContain(listed.Value, static e => e.Path.ToString() == "old.txt");
    }

    [Fact]
    public async Task Move_SourceTrulyMissing_StaysAnHonestFailure()
    {
        // the probe must not turn every 404 into wishful success: no destination on the ground
        var moved = await _server.CreateStore().MoveAsync(
            RemotePath.Parse("never-was.txt"), RemotePath.Parse("nowhere.txt"), CancellationToken.None);

        Assert.True(moved.IsFailure);
        Assert.Equal(ErrorKind.NotFound, moved.Error.Kind);
    }

    [Fact]
    public async Task Delete_TargetAlreadyGone_AnswersSuccess()
    {
        // "gone" is the desired end state itself - the idempotent reading the MKCOL 405 line knows
        var deleted = await _server.CreateStore().DeleteAsync(RemotePath.Parse("was-deleted-by-someone-else.txt"), CancellationToken.None);

        Assert.True(deleted.IsSuccess);
    }
}
