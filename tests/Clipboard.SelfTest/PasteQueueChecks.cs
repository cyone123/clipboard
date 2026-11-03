using Clip;
using Microsoft.Data.Sqlite;
using System.Text;

internal static class PasteQueueChecks
{
    internal static async Task RunAsync(Action<bool, string> check)
    {
        var directory = Path.Combine(Path.GetTempPath(), "ClipQueueTest", Guid.NewGuid().ToString("N"));
        var repository = new HistoryRepository(directory);
        HistoryItem Capture(string text, string? session) => repository.Upsert("text:" + HistoryRepository.Hash(Encoding.UTF8.GetBytes(text)),
            "text", text, null, null, 0, 0, 0, null, "original", "test", session);
        bool Reject(Action action) { try { action(); return false; } catch (InvalidOperationException) { return true; } }

        check(repository.GetQueueState() is { State: "Idle", Count: 0, Cursor: 0 }, "queue initializes idle without entries");
        Capture("before collection", null);
        repository.SetQueueCollecting(true);
        var session = repository.GetQueueState().Session;
        var a = Capture("A", session); var b = Capture("B", session); var repeated = Capture("A", session); var c = Capture("C", session);
        check(repository.GetQueueRows().Select(r => r.Title).SequenceEqual(new[] { "A", "B", "C" }) && repository.Search("A").Single().Id == repeated.Id,
            "AT-03 collection deduplicates A B A C and retains one history identity for A");
        Capture("admitted before collection", null);
        Capture("wrong session", "stale-session");
        check(repository.GetQueueState().Count == 3, "only copies admitted into the current collection session are enqueued");
        check(repository.BeginQueuePaste() is null, "collection must end before FIFO consumption");
        repository.SetQueueCollecting(false);
        Capture("after collection", session);
        check(repository.GetQueueState().Count == 3, "external copying outside collection leaves queue unchanged");
        repository.AddToQueue(new[] { a.Id });
        var rows = repository.GetQueueRows();
        check(rows.Select(r => r.Title).SequenceEqual(new[] { "A", "B", "C", "A" }) && rows.Select(r => r.Id).Distinct().Count() == 4,
            "AT-04 manual duplicate has an independent queue entry");

        var firstLease = repository.BeginQueuePaste()!;
        check(firstLease.Item.Text == "A" && repository.BeginQueuePaste() is null, "in-flight lease excludes overlapping paste requests");
        check(Reject(() => repository.ClearQueue()) && Reject(() => repository.AddToQueue(new[] { b.Id })) && Reject(repository.BackQueue),
            "editing cannot invalidate a pending paste");
        repository.FinishQueuePaste(firstLease, false);
        check(repository.GetQueueState() is { Cursor: 0, State: "Ready" }, "clipboard or input failure retains cursor for retry");
        check(Reject(() => repository.FinishQueuePaste(firstLease, true)), "stale paste completion cannot advance cursor");
        var texts = new List<string?>();
        while (repository.BeginQueuePaste() is { } lease)
        { texts.Add(lease.Item.Text); repository.FinishQueuePaste(lease, true); }
        check(texts.SequenceEqual(new[] { "A", "B", "C", "A" }) && repository.GetQueueState() is { State: "Completed", Cursor: 4 },
            "AT-05 FIFO requests consume each independent entry once and stop at completion");
        repository.BackQueue(); repository.BackQueue();
        check(repository.GetQueueState() is { State: "Ready", Cursor: 2 }, "back moves cursor without deleting entries");
        repository = new HistoryRepository(directory);
        check(repository.GetQueueState() is { State: "Ready", Cursor: 2, Count: 4 } && repository.GetQueueRows()[2].Progress == "下一项",
            "AT-06 reopen restores queue and cursor without advancing or invoking input");

        var state = repository.GetQueueState(); var order = repository.GetQueueRows().Select(r => r.Id).ToArray();
        (order[2], order[3]) = (order[3], order[2]);
        repository.ReorderQueue(order, state.Revision);
        check(repository.GetQueueRows().Select(r => r.Title).SequenceEqual(new[] { "A", "B", "A", "C" }), "pending entries can be reordered persistently");
        check(Reject(() => repository.ReorderQueue(order, state.Revision)), "concurrent queue change rejects stale drag completion");
        (order[0], order[2]) = (order[2], order[0]);
        check(Reject(() => repository.ReorderQueue(order, repository.GetQueueState().Revision)), "sorting cannot cross the consumed prefix");
        var currentOrder = repository.GetQueueRows().Select(r => r.Id).ToArray();
        check(Reject(() => repository.ReorderQueue(currentOrder[..^1], repository.GetQueueState().Revision)), "partial drag order cannot silently remove queue entries");
        repository.RemoveQueueEntry(currentOrder[0]);
        check(repository.GetQueueState() is { Cursor: 1, Count: 3 } && repository.BeginQueuePaste() is { Item.Text: "A" },
            "removing a consumed entry preserves the next pending item");
        // Simulate a crash after clipboard/input work but before cursor commit.
        repository = new HistoryRepository(directory);
        check(repository.GetQueueState() is { State: "Ready", Cursor: 1 }, "interrupted paste recovers ready at the uncommitted cursor");
        repository.Delete();
        var retainedLease = repository.BeginQueuePaste()!;
        check(retainedLease.Item.Text == "A", "queue text snapshot survives deletion of all history");
        repository.FinishQueuePaste(retainedLease, false);
        repository.ClearQueue();
        check(repository.GetQueueState() is { State: "Idle", Cursor: 0, Count: 0 }, "clear cancels collection and releases snapshots");

        var text = repository.UpsertText(new string('长', 10000) + "tail", null);
        check(Reject(() => repository.AddToQueue(new[] { text.Id, "missing-id" })) && repository.GetQueueState().Count == 0,
            "manual multi-add rolls back atomically if a history item is unavailable");
        repository.AddToQueue(new[] { text.Id });
        check(repository.GetQueueRows().Single().Title.Length == 200 && repository.BeginQueuePaste()!.Item.Text == text.Text,
            "queue previews stay bounded while paste retains full text");
        repository = new HistoryRepository(directory); repository.ClearQueue();
        repository.BackQueue();
        check(repository.GetQueueState().Cursor == 0, "back at the beginning does not underflow");
        var evicted = repository.UpsertText("retained despite eviction", null);
        repository.AddToQueue(new[] { evicted.Id }); repository.EnforceLimits(0, 0);
        var evictionLease = repository.BeginQueuePaste()!;
        check(repository.GetActive(evicted.Id) is null && evictionLease.Item.Text == evicted.Text,
            "capacity eviction preserves independent queue text snapshot");
        repository.FinishQueuePaste(evictionLease, false); repository.ClearQueue();

        var images = new ImageStore(directory);
        using var bitmap = new Windows.Graphics.Imaging.SoftwareBitmap(Windows.Graphics.Imaging.BitmapPixelFormat.Bgra8, 2, 1,
            Windows.Graphics.Imaging.BitmapAlphaMode.Premultiplied);
        var imported = await images.ImportAsync(await ImageStore.EncodeAsync(bitmap, Windows.Graphics.Imaging.BitmapEncoder.PngEncoderId), "PNG");
        var image = repository.Upsert("image:" + imported.Hash, "image", null, imported.Hash, imported.Mime,
            imported.Width, imported.Height, imported.Bytes, imported.Format, imported.Representation, null);
        repository.AddToQueue(new[] { image.Id }); repository.Delete(new[] { image.Id });
        images.CollectOrphans(repository.LiveBlobHashes());
        check(File.Exists(images.OriginalPath(imported.Hash)) && repository.GetQueueRows().Single().Title == "图片",
            "history deletion does not collect blobs referenced by queue snapshots");
        var imageLease = repository.BeginQueuePaste()!;
        var prepared = await images.PrepareClipboardAsync(imageLease.Item);
        check(prepared.Png.Length > 0 && prepared.Dib.Length > 0, "deleted-history image snapshot still supports clipboard representations");
        repository.FinishQueuePaste(imageLease, true);
        repository.BackQueue();
        check(repository.BeginQueuePaste()!.Item.BlobId == imported.Hash, "completed image queue remains available for explicit retry");
        repository = new HistoryRepository(directory); repository.ClearQueue(); images.CollectOrphans(repository.LiveBlobHashes());
        check(!File.Exists(images.OriginalPath(imported.Hash)), "clearing queue releases the final image reference for garbage collection");

        repository.SetQueueCollecting(true); session = repository.GetQueueState().Session;
        Capture("collected", session);
        repository = new HistoryRepository(directory);
        check(repository.GetQueueState().Collecting && repository.GetQueueState().Session == session, "restart restores explicit collection state");
        repository.ClearQueue(); repository.SetQueueCollecting(true);
        Capture("late old capture", session);
        check(repository.GetQueueState().Count == 0, "reset session rejects stale copies from a previous queue");

        var migrateDirectory = Path.Combine(directory, "migration");
        var legacy = new HistoryRepository(migrateDirectory); var legacyItem = legacy.UpsertText("legacy history", null);
        legacy.SetFavorite(new[] { legacyItem.Id }, true); legacy.SetSetting("preferences", new AppSettings { Hotkey = "X" }.Serialize());
        using (var db = new SqliteConnection($"Data Source={Path.Combine(migrateDirectory, "history.db")}"))
        {
            db.Open(); using var cmd = db.CreateCommand(); cmd.CommandText = "DROP TABLE queue_entries; DROP TABLE paste_queue; PRAGMA user_version=2"; cmd.ExecuteNonQuery();
        }
        var migrated = new HistoryRepository(migrateDirectory);
        check(migrated.GetQueueState().Count == 0 && migrated.Search(favorites: true).Single().Id == legacyItem.Id
            && AppSettings.Load(migrated.GetSetting("preferences")).Hotkey == "X", "v2 migration preserves existing history, favorites and preferences");
        migrated.AddToQueue(new[] { legacyItem.Id, legacyItem.Id });
        var legacyQueueIds = migrated.GetQueueRows().Select(row => row.Id).ToArray();
        using (var db = new SqliteConnection($"Data Source={Path.Combine(migrateDirectory, "history.db")}"))
        {
            db.Open(); using var cmd = db.CreateCommand();
            cmd.CommandText = """
                ALTER TABLE items ADD COLUMN copy_count INTEGER NOT NULL DEFAULT 7;
                CREATE TABLE captures(id TEXT PRIMARY KEY,item_id TEXT NOT NULL,captured_at INTEGER NOT NULL,source_app TEXT);
                INSERT INTO captures SELECT id,id,last_at,'test' FROM items;
                UPDATE queue_entries SET snapshot=json_set(snapshot,'$.CopyCount',7);
                INSERT INTO previous_queue VALUES(1,1);
                INSERT INTO previous_queue_entries SELECT * FROM queue_entries;
                UPDATE paste_queue SET cursor=1,state='Ready';
                PRAGMA user_version=4;
                """;
            cmd.ExecuteNonQuery();
        }
        migrated = new HistoryRepository(migrateDirectory);
        using (var db = new SqliteConnection($"Data Source={Path.Combine(migrateDirectory, "history.db")}"))
        {
            db.Open(); using var cmd = db.CreateCommand();
            cmd.CommandText = """
                SELECT (SELECT count(*) FROM pragma_table_info('items') WHERE name='copy_count')
                    +(SELECT count(*) FROM sqlite_master WHERE type='table' AND name='captures')
                    +(SELECT count(*) FROM queue_entries WHERE json_type(snapshot,'$.CopyCount') IS NOT NULL)
                    +(SELECT count(*) FROM previous_queue_entries WHERE json_type(snapshot,'$.CopyCount') IS NOT NULL)
                """;
            check(Convert.ToInt32(cmd.ExecuteScalar()) == 0, "v5 migration removes stored copy counts, capture events and queue snapshot counts");
        }
        check(migrated.GetQueueState() is { Count: 2, Cursor: 1, HasPrevious: true }
            && migrated.GetQueueRows().Select(row => row.Id).SequenceEqual(legacyQueueIds)
            && migrated.Search(favorites: true).Single().Id == legacyItem.Id,
            "copy-count removal preserves history, favorites, ordered queue entries and cursor");
        var legacyLease = migrated.BeginQueuePaste()!;
        check(legacyLease.Item.Text == "legacy history", "migrated queue snapshots remain pasteable");
        migrated.FinishQueuePaste(legacyLease, true);
        migrated.RestorePreviousQueue();
        check(migrated.GetQueueState() is { Count: 2, Cursor: 1 }
            && migrated.GetQueueRows().Select(row => row.Id).SequenceEqual(legacyQueueIds), "count removal preserves previous queue recovery and cursor");
        var beforeRepeat = migrated.Search().Single();
        check(migrated.UpsertText("legacy history", null).Id == beforeRepeat.Id && migrated.Search().Count == 1,
            "migrated history continues deduplicating copies without recreating count storage");
        var defaults = AppSettings.Load("{\"Hotkey\":\"X\"}");
        check(defaults.Hotkey == "X" && defaults.CollectHotkey == "Q" && defaults.NextHotkey == "J" && defaults.BackHotkey == "K",
            "legacy preferences acquire configurable queue hotkey defaults");
        check(defaults.QueueStartBehavior == "Auto" && AppSettings.Load("{\"QueueStartBehavior\":\"invalid\"}").QueueStartBehavior == "Auto",
            "legacy or invalid queue collection preference defaults to automatic selection without a prompt");
        foreach (var behavior in new[] { "Auto", "Replace", "Append", "Ask" })
        {
            var settings = new AppSettings { QueueStartBehavior = behavior };
            migrated.SetSetting("preferences", settings.Serialize());
            check(AppSettings.Load(new HistoryRepository(migrateDirectory).GetSetting("preferences")).QueueStartBehavior == behavior,
                $"queue collection preference {behavior} survives save and reopen");
        }
    }
}
