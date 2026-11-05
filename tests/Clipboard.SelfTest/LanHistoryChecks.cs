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
        // Simulate the installed v5 schema: LAN tables are additive, existing local data is preserved.
        using (var db = new SqliteConnection($"Data Source={Path.Combine(root, "a", "history.db")}"))
        { db.Open(); using var cmd = db.CreateCommand(); cmd.CommandText = "PRAGMA user_version=5"; cmd.ExecuteNonQuery(); }
        var upgraded = new HistoryRepository(Path.Combine(root, "a"));
        check(upgraded.Search().Single().Id == fresh.Id && upgraded.Changes([]).Count == a.Changes([]).Count, "v5 upgrade preserves history and durable synchronization state");
    }
}
