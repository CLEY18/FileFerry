using FileFerry.Data.Sqlite;

namespace FileFerry.ContractTests.Data;

/// <summary>
/// The single writer: a write must never enqueue another — the pump waits for the item it
/// executes, so a reentrant call would wait forever for the pump that waits for it.
/// </summary>
[Trait("Category", "Unit")]
public sealed class WriteQueueTests
{
    [Fact]
    public async Task Reentrant_enqueue_is_refused_immediately()
    {
        await using var queue = new WriteQueue();

        var outer = queue.RunAsync(() => queue.RunAsync(() => Task.CompletedTask));
        var finished = await Task.WhenAny(outer, Task.Delay(TimeSpan.FromSeconds(5)));

        Assert.Same(outer, finished);
        await Assert.ThrowsAsync<InvalidOperationException>(() => outer);
    }
}
