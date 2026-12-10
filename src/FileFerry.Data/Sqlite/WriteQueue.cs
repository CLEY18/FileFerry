using System.Threading.Channels;

namespace FileFerry.Data.Sqlite;

/// <summary>
/// SQLite's single writer via <c>System.Threading.Channels</c>: every change
/// lines up in one queue and executes sequentially — no baseline/journal reordering.
/// A <see cref="RunAsync"/> call returns only after the write actually happened
/// (durability "before return").
/// </summary>
public sealed class WriteQueue : IAsyncDisposable
{
    private readonly Channel<WorkItem> _queue = Channel.CreateUnbounded<WorkItem>(
        new UnboundedChannelOptions { SingleReader = true });
    private readonly Task _pump;

    /// <summary>The pump's context: a write must not enqueue another (the pump waits for it).</summary>
    private static readonly AsyncLocal<bool> InsideWrite = new();

    /// <summary>
    /// Create the queue and start its reading executor.
    /// </summary>
    public WriteQueue() => _pump = Task.Run(PumpAsync);

    /// <summary>
    /// Enqueue one write unit and await its execution (or that write's failure). The work
    /// carries its own patience: whatever cancellation its closure holds reaches it in the pump.
    /// Never called from inside another write — a reentrant enqueue is refused outright.
    /// </summary>
    public Task RunAsync(Func<Task> work)
    {
        ArgumentNullException.ThrowIfNull(work);
        return EnqueueAsync(_ => work());
    }

    /// <summary>
    /// Enqueue a durable record — a write that documents something that already happened in
    /// the world (a journal stamp, a projection, a run-log, a buffer-index row). The pump hands
    /// it the queue's own patience instead of any caller's: a stop button cancels the transfer,
    /// it must never undo such a record mid-flight, and the returned task completes when the
    /// record is on disk.
    /// </summary>
    public Task RunDurableAsync(Func<CancellationToken, Task> work)
    {
        ArgumentNullException.ThrowIfNull(work);
        return EnqueueAsync(work);
    }

    private Task EnqueueAsync(Func<CancellationToken, Task> work)
    {
        if (InsideWrite.Value)
        {
            throw new InvalidOperationException(
                "A write must not enqueue another: the pump waits for the item it executes, "
                + "so a reentrant call would wait forever for the pump that waits for it.");
        }

        var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        return _queue.Writer.TryWrite(new WorkItem(work, completion))
            ? completion.Task
            : Task.FromException(new ObjectDisposedException(nameof(WriteQueue)));
    }

    /// <summary>
    /// Complete the queue and await the drained tail.
    /// </summary>
    public ValueTask DisposeAsync()
    {
        _queue.Writer.TryComplete();
        return new ValueTask(_pump);
    }

    /// <summary>
    /// Sequential executor: one write failure does not kill the queue — it reaches only
    /// its own caller.
    /// </summary>
    private async Task PumpAsync()
    {
        InsideWrite.Value = true;
        await foreach (var item in _queue.Reader.ReadAllAsync().ConfigureAwait(false))
        {
            try
            {
                await item.Work(CancellationToken.None).ConfigureAwait(false);
                item.Result.SetResult();
            }
            catch (Exception exception)
            {
                item.Result.SetException(exception);
            }
        }
    }

    /// <summary>
    /// Unit: the work plus its own completion.
    /// </summary>
    private readonly record struct WorkItem(Func<CancellationToken, Task> Work, TaskCompletionSource Result);
}
