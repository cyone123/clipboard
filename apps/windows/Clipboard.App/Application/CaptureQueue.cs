namespace Clip;

internal sealed class CaptureQueueFullException : Exception { }

// The limits cover raw payloads in BOTH the waiting queue and the active processor.
// Decode/encode scratch buffers are separate and only one processor can allocate them.
internal sealed class CaptureQueue(Func<ClipboardPayload, Task> process, int maxEntries = 8, int maxBytes = 192 * 1024 * 1024)
{
    private sealed class Work(ClipboardPayload? payload, long bytes, Func<Task>? operation = null)
    {
        internal ClipboardPayload? Payload = payload;
        internal readonly long Bytes = bytes;
        internal readonly Func<Task>? Operation = operation;
        internal readonly TaskCompletionSource Completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    // Commands share FIFO ordering with copies. They do not retain clipboard data or
    // consume the bounded payload budget, and may serve as a fence for a paste lease.
    internal Task RunAsync(Func<Task> operation)
    {
        lock (gate)
        {
            if (stopped) throw new OperationCanceledException("Capture queue stopped");
            var work = new Work(null, 0, operation);
            pending.Enqueue(work); worker ??= Task.Run(ConsumeAsync);
            return work.Completion.Task;
        }
    }

    internal async Task<IDisposable> PauseAfterPendingAsync()
    {
        var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _ = RunAsync(async () => { ready.SetResult(); await release.Task.ConfigureAwait(false); });
        await ready.Task.ConfigureAwait(false);
        return new Pause(release);
    }
    private sealed class Pause(TaskCompletionSource release) : IDisposable
    { public void Dispose() => release.TrySetResult(); }
    private readonly object gate = new();
    private readonly Queue<Work> pending = new();
    private int entries;
    private long bytes;
    private bool stopped;
    private Task? worker;

    // Read synchronously on the clipboard's owning thread, checking sizes against the supplied
    // budget BEFORE allocating. No payload is retained by a producer waiting for capacity.
    internal Task Enqueue(Func<int, ClipboardPayload?> read)
    {
        lock (gate)
        {
            if (stopped) throw new OperationCanceledException("Capture queue stopped");
            if (entries >= maxEntries || bytes >= maxBytes) throw new CaptureQueueFullException();
            var payload = read(checked(maxBytes - (int)bytes));
            if (payload is null) return Task.CompletedTask;
            var size = (payload.Image?.LongLength ?? 0) + (payload.Text?.Length ?? 0) * 2L
                + (payload.FilePaths?.Sum(path => (path.Length + 1L) * sizeof(char)) ?? 0);
            if (size > maxBytes - bytes) throw new CaptureQueueFullException();
            var work = new Work(payload, size);
            pending.Enqueue(work);
            entries++; bytes += size;
            worker ??= Task.Run(ConsumeAsync);
            return work.Completion.Task;
        }
    }

    private async Task ConsumeAsync()
    {
        while (true)
        {
            Work work;
            lock (gate)
            {
                if (!pending.TryDequeue(out work!)) { worker = null; return; }
            }
            Exception? error = null;
            try
            {
                if (work.Operation is not null) await work.Operation().ConfigureAwait(false);
                else await process(work.Payload!).ConfigureAwait(false);
            }
            catch (Exception ex) { error = ex; }
            finally
            {
                work.Payload = null;
                if (work.Operation is null) lock (gate) { entries--; bytes -= work.Bytes; }
            }
            if (error is null) work.Completion.TrySetResult();
            else work.Completion.TrySetException(error);
        }
    }

    internal Task StopAsync()
    {
        lock (gate) { stopped = true; return worker ?? Task.CompletedTask; }
    }
    internal Task DrainAsync()
    { lock (gate) return worker ?? Task.CompletedTask; }
}
