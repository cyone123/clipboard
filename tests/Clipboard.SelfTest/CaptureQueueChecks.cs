using Clip;

internal static class CaptureQueueChecks
{
    internal static async Task RunAsync(Action<bool, string> check)
    {
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var order = new List<uint>();
        var queue = new CaptureQueue(async payload =>
        {
            order.Add(payload.Sequence);
            if (payload.Sequence == 1) { started.SetResult(); await release.Task; }
        }, maxEntries: 3, maxBytes: 10);
        var first = queue.Enqueue(remaining => new(1, null, new byte[6]));
        await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var remainingSeen = -1;
        var rejected = false;
        try
        {
            _ = queue.Enqueue(remaining =>
            {
                remainingSeen = remaining;
                // Match native capture: check the source size before allocating its payload.
                if (remaining < 5) throw new CaptureQueueFullException();
                return new(2, null, new byte[5]);
            });
        }
        catch (CaptureQueueFullException) { rejected = true; }
        check(rejected && remainingSeen == 4, "capture admission budgets the actively processing image before allocating another");
        var second = queue.Enqueue(remaining => new(2, "ab"));
        var readCalled = false;
        rejected = false;
        try { _ = queue.Enqueue(remaining => { readCalled = true; return new(3, "c"); }); }
        catch (CaptureQueueFullException) { rejected = true; }
        check(rejected && !readCalled, "capture byte limit counts waiting UTF-16 text and rejects before reading");
        var drained = queue.StopAsync();
        check(!drained.IsCompleted, "capture shutdown waits for accepted work");
        release.SetResult();
        await Task.WhenAll(first, second, drained).WaitAsync(TimeSpan.FromSeconds(5));
        check(order.SequenceEqual(new uint[] { 1, 2 }), "accepted captures process once in FIFO order before shutdown completes");
        readCalled = false;
        rejected = false;
        try { _ = queue.Enqueue(remaining => { readCalled = true; return new(4, "d"); }); }
        catch (OperationCanceledException) { rejected = true; }
        check(rejected && !readCalled, "stopped capture queue rejects before reading clipboard data");

        started = new(TaskCreationOptions.RunContinuationsAsynchronously);
        release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        var countQueue = new CaptureQueue(async _ => { started.SetResult(); await release.Task; }, maxEntries: 1, maxBytes: 100);
        var active = countQueue.Enqueue(_ => new(1, "a"));
        await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        rejected = false; readCalled = false;
        try { _ = countQueue.Enqueue(_ => { readCalled = true; return new(2, "b"); }); }
        catch (CaptureQueueFullException) { rejected = true; }
        check(rejected && !readCalled, "capture entry limit includes the dequeued active item");
        release.SetResult();
        await Task.WhenAll(active, countQueue.StopAsync()).WaitAsync(TimeSpan.FromSeconds(5));

        var completed = new List<uint>();
        var errorQueue = new CaptureQueue(payload =>
        {
            if (payload.Sequence == 1) throw new InvalidDataException("test failure");
            completed.Add(payload.Sequence);
            return Task.CompletedTask;
        }, maxEntries: 2, maxBytes: 10);
        rejected = false;
        try { await errorQueue.Enqueue(_ => new(1, null, new byte[10])).WaitAsync(TimeSpan.FromSeconds(5)); }
        catch (InvalidDataException) { rejected = true; }
        remainingSeen = 0;
        await errorQueue.Enqueue(remaining => { remainingSeen = remaining; return new(2, null, new byte[10]); }).WaitAsync(TimeSpan.FromSeconds(5));
        await errorQueue.StopAsync();
        check(rejected && remainingSeen == 10 && completed.SequenceEqual(new uint[] { 2 }),
            "failed capture releases its full budget and does not stop subsequent work");
    }
}
