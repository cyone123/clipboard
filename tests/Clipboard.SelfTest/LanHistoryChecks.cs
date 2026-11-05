using Clip;
using Clip.Lan;
using Microsoft.Data.Sqlite;

internal static class LanHistoryChecks
{
    public static void Run(Action<bool, string> check)
    {
        var root = Path.Combine(Path.GetTempPath(), "ClipLanHistory", Protocol.Id());
        var a = new HistoryRepository(Path.Combine(root, "a")); var b = new HistoryRepository(Path.Combine(root, "b"));
        var old = a.UpsertText("before LAN", null); a.SetFavorite([old.Id], true);
        check(a.Changes([]).Count == 0, "LAN disabled stores no outgoing clipboard events");
        a.EnableLan(new string('a', 32)); b.EnableLan(new string('b', 32)); a.EnableLan(new string('a', 32));
        var events = a.Changes([]); check(events.Count == 1, "existing active history initializes once after explicit enable");
        b.Receive(events); b.StoreText(events.Single().PayloadHash!, Protocol.Utf8("before LAN")); b.Receive(events);
        check(b.Search().Single().Favorite && b.Changes([]).Count == 1, "remote materialization preserves favorite without capture echo");
        a.Delete([old.Id]); b.Receive(a.Changes([])); b.Receive(events);
        check(b.Search().Count == 0 && b.GetQueueState().Count == 0, "remote delete cannot resurrect history or alter queue");
        var fresh = a.UpsertText("before LAN", null); b.Receive(a.Changes([])); b.StoreText(events.Single().PayloadHash!, Protocol.Utf8("before LAN"));
        check(fresh.Id != old.Id && b.Search().Count == 1, "LAN recopy after delete creates surviving lifecycle");
        check(new HistoryRepository(Path.Combine(root, "a")).Changes([]).Count == a.Changes([]).Count, "durable LAN log survives repository reopen");
        // Recreate the actual installed v5 boundary, with no LAN tables.
        using (var db = new SqliteConnection($"Data Source={Path.Combine(root, "a", "history.db")}"))
        { db.Open(); using var cmd = db.CreateCommand(); cmd.CommandText = "DROP TABLE lan_meta; DROP TABLE lan_events; DROP TABLE lan_lives; DROP TABLE lan_payloads; DROP TABLE lan_peers; DROP TABLE lan_evicted; PRAGMA user_version=5"; cmd.ExecuteNonQuery(); }
        var upgraded = new HistoryRepository(Path.Combine(root, "a"));
        check(upgraded.Search().Single().Id == fresh.Id && upgraded.Changes([]).Count == 0, "real v5 upgrade preserves history without exporting before consent");
        var imageRoot = Path.Combine(root, "images"); var imageRepo = new HistoryRepository(imageRoot); imageRepo.EnableLan(new string('e', 32));
        var imageStore = new ImageStore(imageRoot); var sequence = 0L;
        foreach (var name in new[] { "transparent.png", "rotated.jpg", "static.webp" })
        {
            var path = Path.Combine(Environment.CurrentDirectory, "apps/android/app/src/test/resources/images", name);
            var data = File.ReadAllBytes(path); var image = imageStore.ImportAsync(data, "LAN").GetAwaiter().GetResult();
            var asset = new Change(1, Protocol.Id(), new string('f', 32), ++sequence, sequence, "upsert", "image:" + image.Hash, [Protocol.Id()], 1, false, image.Hash, data.Length, image.Mime, image.Width, image.Height, "original");
            imageRepo.Receive([asset]); imageRepo.InstallLanImage(asset, image);
            check(File.ReadAllBytes(imageStore.OriginalPath(image.Hash)).SequenceEqual(data) && imageRepo.ActiveLanItem(asset.ContentId) is not null, $"LAN {name} keeps original bytes and materializes through native Windows decoder");
        }
        check(imageRepo.GetQueueState().Count == 0 && imageRepo.Changes([]).Count == 3, "remote image import cannot create capture echo or queue entries");
    }
}
