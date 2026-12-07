using Clip;
using Microsoft.Data.Sqlite;
using System.Collections.Concurrent;
using Windows.Graphics.Imaging;

internal static class AutomaticQueueChecks
{
    private sealed class Clipboard : IClipboardCapture
    {
        public uint CurrentSequence { get; private set; }
        public int MaxImageBytes { get; set; }
        internal ClipboardPayload? Payload;
        internal int Reads;
        internal void Publish(string? text, byte[]? image = null, string source = "test", bool unreadable = false)
        {
            CurrentSequence++;
            Payload = unreadable ? null : new(CurrentSequence, text, image, image is null ? null : "PNG", source);
        }
        public ClipboardPayload? Read(int maxPayloadBytes, bool captureFiles = false) { Reads++; return Payload; }
    }
    private sealed class Context : IAsyncDisposable
    {
        internal readonly string DirectoryPath;
        internal readonly HistoryRepository Repository;
        internal readonly ImageStore Images;
        internal readonly Clipboard Clipboard = new();
        internal readonly HistoryService Service;
        internal readonly ConcurrentQueue<Exception> Errors = new();
        internal long Now;
        internal Context(string? directory = null, AppSettings? settings = null)
        {
            DirectoryPath = directory ?? Path.Combine(Path.GetTempPath(), "ClipAutomaticQueueTest", Guid.NewGuid().ToString("N"));
            Repository = new(DirectoryPath); Images = new(DirectoryPath);
            if (settings is not null) Repository.SetSetting("preferences", settings.Serialize());
            else if (directory is null) Repository.SetSetting("preferences", new AppSettings { QueueCollectionMode = "Automatic" }.Serialize());
            Service = new(Clipboard, Repository, Images, () => Now, log: (_, error) => Errors.Enqueue(error));
        }
        internal Task Copy(string text, long at, string source = "test")
        { Now = at; Clipboard.Publish(text, source: source); return Service.CaptureAsync(); }
        internal Task Image(byte[] bytes, long at)
        { Now = at; Clipboard.Publish(null, bytes); return Service.CaptureAsync(); }
        internal Task Ignore(long at)
        { Now = at; Clipboard.Publish(null, unreadable: true); return Service.CaptureAsync(); }
        internal string[] Titles => Repository.GetQueueRows().Select(r => r.Title).ToArray();
        internal async Task Consume(bool triggered = true)
        {
            var lease = await Service.BeginQueuePasteAsync() ?? throw new Exception("Expected a queue paste lease");
            await Service.FinishQueuePasteAsync(lease, triggered);
        }
        public async ValueTask DisposeAsync() => await Service.DrainAsync().WaitAsync(TimeSpan.FromSeconds(10));
    }

    internal static async Task RunAsync(Action<bool, string> check)
    {
        check(AppSettings.Load(null).QueueStartBehavior == "Auto"
            && AppSettings.Load("{}").QueueStartBehavior == "Auto"
            && (new AppSettings { QueueStartBehavior = "Append" }).Validate().QueueStartBehavior == "Append",
            "manual start defaults to Auto while preserving explicit existing preferences");
        await using (var context = new Context(settings: new AppSettings()))
        {
            var emptySession = context.Repository.GetQueueState().Session;
            await context.Service.SetQueueCollectingAsync(true);
            check(context.Repository.GetQueueState() is { Count: 0, Cursor: 0, Collecting: true }
                && context.Repository.GetQueueState().Session != emptySession, "Auto manual start creates a fresh empty queue");
            await context.Copy("A", 0); await context.Copy("B", 1);
            await context.Consume();
            var pending = context.Repository.GetQueueState();
            await context.Service.SetQueueCollectingAsync(true);
            check(context.Repository.GetQueueState() is { Count: 2, Cursor: 1, Collecting: true }
                && context.Repository.GetQueueState().Session == pending.Session, "Auto manual start preserves pending entries and consumption cursor");
            await context.Consume(false);
            await context.Service.SetQueueCollectingAsync(true);
            check(context.Repository.GetQueueState().Session == pending.Session, "failed paste leaves pending content for Auto start to append");
            await context.Consume();
            await context.Service.SetQueueCollectingAsync(true);
            check(context.Repository.GetQueueState() is { Count: 0, Cursor: 0, Collecting: true }
                && context.Repository.GetQueueState().Session != pending.Session, "Auto manual start replaces a fully triggered queue");
            await context.Copy("A", 2);
            check(context.Titles.SequenceEqual(new[] { "A" }), "fresh manual queue accepts content consumed in the previous queue");
        }
        check(new AppSettings().QueueCollectionMode == "Manual" && new AppSettings().AutoQueueIntervalSeconds == 30,
            "automatic queues are opt-in with a 30-second default interval");
        var invalid = AppSettings.Load("{\"QueueCollectionMode\":\"invalid\",\"AutoQueueIntervalSeconds\":0}");
        check(invalid.QueueCollectionMode == "Manual" && invalid.AutoQueueIntervalSeconds == 1
            && (new AppSettings { AutoQueueIntervalSeconds = int.MaxValue }).Validate().AutoQueueIntervalSeconds == 86400,
            "collection mode and interval validation preserve manual defaults and bounded integer seconds");

        await using (var context = new Context())
        {
            await context.Copy("A", 0); await context.Copy("B", 20000); await context.Copy("C", 40000);
            check(context.Titles.SequenceEqual(new[] { "A", "B", "C" }) && !context.Repository.GetQueueState().HasPrevious,
                "0s A, 20s B and 40s C use the sliding interval rather than the group's start time");
            await context.Copy("D", 75000);
            check(context.Titles.SequenceEqual(new[] { "D" }) && context.Repository.GetQueueState().HasPrevious,
                "75s D replaces the queue only on the next qualifying copy and retains the previous queue");
            await context.Service.RestorePreviousQueueAsync();
            check(context.Titles.SequenceEqual(new[] { "A", "B", "C" }) && !context.Repository.GetQueueState().HasPrevious,
                "restore replaces the active queue without merging or retaining additional backups");
            await context.Copy("E", 1000000);
            check(context.Titles.SequenceEqual(new[] { "A", "B", "C", "E" }), "first copy after restore appends regardless of elapsed time");
        }

        await using (var context = new Context())
        {
            await context.Copy("A", 0); await context.Copy("A", 25000); await context.Copy("B", 50000);
            check(context.Titles.SequenceEqual(new[] { "A", "B" }) && context.Repository.Search("A").Count == 1,
                "deduplicated external copying refreshes the sliding timer and retains one history record");
            await context.Copy("C", 80000);
            check(context.Titles.SequenceEqual(new[] { "A", "B", "C" }), "copy exactly at the interval boundary appends");
            await context.Copy("D", 110001);
            check(context.Titles.SequenceEqual(new[] { "D" }), "copy one millisecond beyond the interval starts a new queue");
        }

        await using (var context = new Context())
        {
            await context.Copy("A", 0); await context.Copy("B", 1000);
            await context.Consume();
            await context.Copy("A", 2000); await context.Copy("A", 3000);
            check(context.Titles.SequenceEqual(new[] { "A", "B", "A" }) && context.Repository.GetQueueState().Cursor == 1,
                "automatic deduplication allows consumed A again but deduplicates the unconsumed A");
            await context.Consume(triggered: false);
            check(context.Repository.GetQueueState().Cursor == 1, "failed automatic-queue paste retains its cursor");
            await context.Copy("B", 4000);
            check(context.Repository.GetQueueState().Count == 3, "failed paste leaves B pending and therefore still deduplicated");
            var a = context.Repository.Search("A").Single();
            await context.Service.ChangeQueueAsync(r => r.AddToQueue(new[] { a.Id, a.Id }));
            check(context.Repository.GetQueueState().Count == 5 && context.Repository.Search("A").Single().Id == a.Id,
                "manual history additions remain independent duplicates in automatic mode");
        }

        await using (var context = new Context())
        {
            await context.Copy("A", 0); await context.Copy("B", 10000);
            context.Now = 90000; await context.Consume(); await context.Copy("C", 100000);
            check(context.Titles.SequenceEqual(new[] { "C" }), "pasting does not refresh the external-copy timer");
            await context.Service.RestorePreviousQueueAsync();
            check(context.Titles.SequenceEqual(new[] { "A", "B" }) && context.Repository.GetQueueState().Cursor == 1,
                "timeout backup retains original order and the consumed cursor");
            await context.Copy("D", 200000); await context.Copy("E", 240000); await context.Copy("F", 280000);
            await context.Service.RestorePreviousQueueAsync();
            check(context.Titles.SequenceEqual(new[] { "E" }), "only the most recently replaced queue can be recovered");
            await context.Copy("G", 1000000); await context.Copy("H", 1040000);
            await context.Service.ChangeQueueAsync(r => r.ClearQueue());
            check(context.Repository.GetQueueState() is { Count: 0, HasPrevious: false }
                && !context.Repository.RestorePreviousQueue(), "clear removes both current and previous snapshots irreversibly");
        }

        await PrivacyChecks(check);
        await LifecycleChecks(check);
        await RecoveryOrderAndAtomicityChecks(check);
        await SlowImageAndPasteChecks(check);
        await BackupImageChecks(check);
    }

    private static async Task PrivacyChecks(Action<bool, string> check)
    {
        await using var context = new Context(settings: new AppSettings { QueueCollectionMode = "Automatic", Exclusions = "secret.exe" });
        await context.Copy("A", 0);
        await context.Copy("excluded", 25000, "secret");
        await context.Ignore(26000); // The native adapter returns null for self writes or unsupported clipboard formats.
        await context.Image(new byte[] { 0, 1, 2 }, 27000);
        await context.Copy("B", 31000);
        check(context.Titles.SequenceEqual(new[] { "B" }) && context.Repository.Search().Count == 2,
            "excluded, unreadable/self-write and invalid-image payloads neither group nor refresh the timer");
        await context.Service.RestorePreviousQueueAsync();
        check(context.Titles.SequenceEqual(new[] { "A" }), "privacy-skipped content enters neither active nor previous snapshots");
        await context.Service.ChangeQueueAsync(r => r.ClearQueue());
        await context.Copy("C", 40000);
        await context.Service.SaveSettingsAsync(context.Service.Settings with { Paused = true });
        var reads = context.Clipboard.Reads;
        await context.Copy("paused", 65000);
        await context.Service.SaveSettingsAsync(context.Service.Settings with { Paused = false });
        await context.Copy("D", 71000);
        check(context.Titles.SequenceEqual(new[] { "D" }) && context.Repository.Search("paused").Count == 0
            && context.Clipboard.Reads == reads + 1, "paused copying is not read, stored, backed up or used to refresh the grouping timer");
    }

    private static async Task LifecycleChecks(Action<bool, string> check)
    {
        string directory;
        await using (var context = new Context())
        {
            directory = context.DirectoryPath;
            await context.Copy("A", 0); await context.Copy("B", 1000); await context.Consume();
            await context.Service.SaveSettingsAsync(context.Service.Settings with { AutoQueueIntervalSeconds = 60 });
            await context.Copy("C", 100000);
            check(context.Titles.SequenceEqual(new[] { "A", "B", "C" }) && context.Repository.GetQueueState().Cursor == 1,
                "interval changes reset grouping while preserving queue and consumption cursor");
            await context.Service.SaveSettingsAsync(context.Service.Settings with { QueueCollectionMode = "Manual" });
            await context.Copy("manual history only", 200000);
            check(context.Repository.GetQueueState().Count == 3 && !context.Service.QueueCollecting,
                "switching to manual retains the queue without silently continuing automatic collection");
            await context.Service.SetQueueCollectingAsync(true);
            await context.Copy("A", 201000);
            check(context.Repository.GetQueueState().Count == 3, "manual-mode collection still deduplicates against consumed entries");
            await context.Service.SaveSettingsAsync(context.Service.Settings with { QueueCollectionMode = "Automatic" });
            await context.Copy("D", 1000000);
            check(context.Repository.GetQueueState() is { Count: 4, Cursor: 1, HasPrevious: false },
                "switching back to automatic resets grouping and appends the first copy");
        }
        await using (var reopened = new Context(directory))
        {
            check(reopened.Repository.GetQueueState() is { Count: 4, Cursor: 1, Busy: false }, "restart retains the queue and cursor without starting a paste");
            await reopened.Copy("E", 2000000);
            check(reopened.Repository.GetQueueState() is { Count: 5, Cursor: 1, HasPrevious: false }, "restart clears the automatic timer so the first copy appends");
            await reopened.Copy("F", 2100000);
        }
        await using (var reopened = new Context(directory))
        {
            check(reopened.Repository.GetQueueState().HasPrevious, "previous queue recovery survives application restart");
            await reopened.Service.RestorePreviousQueueAsync();
            check(reopened.Repository.GetQueueState() is { Count: 5, Cursor: 1, HasPrevious: false }, "restoring after restart preserves the complete backed-up cursor");
        }
        // Exercise a v3 database with existing text, queue and preferences, but no recovery tables.
        using (var db = new SqliteConnection($"Data Source={Path.Combine(directory, "history.db")}"))
        {
            db.Open(); using var cmd = db.CreateCommand();
            cmd.CommandText = "DROP TABLE previous_queue_entries; DROP TABLE previous_queue; PRAGMA user_version=3"; cmd.ExecuteNonQuery();
        }
        var migrated = new HistoryRepository(directory);
        check(migrated.GetQueueState() is { Count: 5, Cursor: 1, HasPrevious: false }
            && AppSettings.Load(migrated.GetSetting("preferences")).QueueCollectionMode == "Automatic",
            "v3 migration preserves queue snapshots, cursor and preferences while adding bounded recovery");
    }

    private static async Task<byte[]> Png()
    {
        using var bitmap = new SoftwareBitmap(BitmapPixelFormat.Bgra8, 2, 1, BitmapAlphaMode.Premultiplied);
        return await ImageStore.EncodeAsync(bitmap, BitmapEncoder.PngEncoderId);
    }
    private static async Task RecoveryOrderAndAtomicityChecks(Action<bool, string> check)
    {
        foreach (var behavior in new[] { "Ask", "Replace" })
        {
            await using var context = new Context(settings: new AppSettings { QueueCollectionMode = "Automatic", QueueStartBehavior = behavior });
            await context.Copy("A", 0); await context.Copy("B", 1000);
            check(context.Titles.SequenceEqual(new[] { "A", "B" }), $"automatic copying ignores explicit manual-start policy {behavior}");
        }
        await using (var context = new Context())
        {
            await context.Copy("A", 0); await context.Copy("B", 1000); await context.Copy("C", 2000);
            await context.Consume();
            var state = context.Repository.GetQueueState(); var ids = context.Repository.GetQueueRows().Select(r => r.Id).ToArray();
            (ids[1], ids[2]) = (ids[2], ids[1]);
            await context.Service.ChangeQueueAsync(r => r.ReorderQueue(ids, state.Revision));
            await context.Copy("D", 33000); await context.Service.RestorePreviousQueueAsync();
            check(context.Titles.SequenceEqual(new[] { "A", "C", "B" }) && context.Repository.GetQueueState().Cursor == 1
                && context.Repository.GetQueueRows().Select(r => r.Id).SequenceEqual(ids), "recovery preserves reordered entries, stable IDs and consumption cursor");
            await context.Consume(); await context.Consume();
            await context.Copy("E", 100000); await context.Consume(); await context.Copy("F", 140000);
            await context.Service.RestorePreviousQueueAsync();
            var restored = context.Repository.GetQueueState();
            check(restored is { Count: 4, Cursor: 4, State: "Completed" }, "a fully consumed previous queue restores as completed without replaying content");
            await context.Copy("E", 1000000);
            var next = await context.Service.BeginQueuePasteAsync() ?? throw new Exception("Expected new copy after completed recovery");
            check(next.Item.Text == "E" && context.Repository.GetQueueState().Cursor == 4,
                "first copy after completed recovery appends at the existing cursor and can be pasted once");
            await context.Service.FinishQueuePasteAsync(next, false);
        }
        await using (var context = new Context())
        {
            await context.Copy("A", 0);
            using var db = new SqliteConnection($"Data Source={Path.Combine(context.DirectoryPath, "history.db")}"); db.Open();
            using var command = db.CreateCommand();
            command.CommandText = "CREATE TRIGGER reject_queue_entry BEFORE INSERT ON queue_entries BEGIN SELECT RAISE(ABORT,'injected queue write failure'); END";
            command.ExecuteNonQuery();
            await context.Copy("B", 31000);
            check(context.Titles.SequenceEqual(new[] { "A" }) && !context.Repository.GetQueueState().HasPrevious
                && context.Repository.Search("B").Count == 0, "failed rollover transaction retains active queue, backup and history atomically");
            command.CommandText = "DROP TRIGGER reject_queue_entry"; command.ExecuteNonQuery();
            await context.Copy("C", 40000);
            check(context.Titles.SequenceEqual(new[] { "C" }), "rolled-back capture does not update the external-copy timer");
        }
    }
    private static async Task WaitUntil(Func<bool> condition)
    {
        var timeout = DateTime.UtcNow.AddSeconds(10);
        while (!condition()) { if (DateTime.UtcNow >= timeout) throw new TimeoutException(); await Task.Delay(20); }
    }

    private static async Task SlowImageAndPasteChecks(Action<bool, string> check)
    {
        await using var context = new Context();
        await context.Copy("A", 0);
        var png = await Png(); var hash = HistoryRepository.Hash(png);
        using var blocker = new SqliteConnection($"Data Source={Path.Combine(context.DirectoryPath, "history.db")}");
        blocker.Open();
        var transaction = blocker.BeginTransaction();
        using (var cmd = blocker.CreateCommand()) { cmd.Transaction = transaction; cmd.CommandText = "UPDATE settings SET value=value"; cmd.ExecuteNonQuery(); }
        var image = context.Image(png, 20000);
        try { await WaitUntil(() => File.Exists(context.Images.OriginalPath(hash))); }
        catch { transaction.Dispose(); throw; }
        var text = context.Copy("C", 40000);
        var paste = context.Service.BeginQueuePasteAsync();
        check(!paste.IsCompleted, "paste waits for accepted slow image and following text to finish committing");
        context.Now = 120000; transaction.Commit(); transaction.Dispose();
        var lease = await paste.WaitAsync(TimeSpan.FromSeconds(10)) ?? throw new Exception("Missing lease");
        await Task.WhenAll(image, text);
        try
        {
            check(context.Titles.SequenceEqual(new[] { "A", "图片", "C" }) && !context.Repository.GetQueueState().HasPrevious,
                "slow image processing groups by admission times 0/20/40s, not its 120s completion time");
            var laterCopy = context.Copy("D", 150000);
            check(!laterCopy.IsCompleted && context.Repository.GetQueueState() is { Count: 3, State: "Pasting" },
                "a copy admitted during paste cannot replace the leased queue before the cursor commits");
            check(await context.Service.BeginQueuePasteAsync() is null, "paste admission rejects overlapping next-item requests");
            await context.Service.FinishQueuePasteAsync(lease, true); lease = null!;
            await laterCopy.WaitAsync(TimeSpan.FromSeconds(10));
            check(context.Titles.SequenceEqual(new[] { "D" }), "post-paste timed-out copy starts a queue after the successful cursor commit");
            await context.Service.RestorePreviousQueueAsync();
            check(context.Repository.GetQueueState() is { Cursor: 1, Count: 3 }, "rollover after an in-flight paste backs up the committed cursor");
            var imageLease = await context.Service.BeginQueuePasteAsync() ?? throw new Exception("Missing image lease");
            check(imageLease.Item.BlobId == hash && File.Exists(context.Images.OriginalPath(hash)), "restored slow image is the next snapshot with a valid original");
            await context.Service.FinishQueuePasteAsync(imageLease, false);
            check(context.Errors.IsEmpty, "ordered capture, paste, timeout and recovery produce no background errors");
        }
        finally { if (lease is not null) await context.Service.FinishQueuePasteAsync(lease, false); }
    }

    private static async Task BackupImageChecks(Action<bool, string> check)
    {
        await using var context = new Context();
        var png = await Png(); var hash = HistoryRepository.Hash(png);
        await context.Image(png, 0); await context.Copy("B", 31000);
        await context.Service.MutateAsync(r => r.Delete());
        check(context.Repository.QueueStatistics().PreviousCount == 1 && File.Exists(context.Images.OriginalPath(hash))
            && context.Repository.LiveBlobHashes().Contains(hash), "backup-only image references survive history deletion and file cleanup");
        await context.Copy("C", 62001);
        check(!File.Exists(context.Images.OriginalPath(hash)), "replacing the single backup immediately releases unreferenced image files");
        await context.Image(png, 63000); await context.Copy("D", 94001);
        await context.Service.MutateAsync(r => r.Delete());
        await context.Service.ChangeQueueAsync(r => r.ClearQueue());
        check(context.Repository.LiveBlobHashes().Count == 0 && !File.Exists(context.Images.OriginalPath(hash)),
            "clear removes recovery references and collects the final backup image");
    }
}
