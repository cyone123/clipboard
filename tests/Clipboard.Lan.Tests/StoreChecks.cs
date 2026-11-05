using Clip.Lan;
using Microsoft.Data.Sqlite;

internal static class StoreChecks
{
    public static void Run(Action<bool, string> check)
    {
        SqliteConnection Make(string device)
        {
            var db = new SqliteConnection("Data Source=:memory:"); db.Open(); SyncRepository.Initialize(db);
            SyncRepository.Meta(db, null, "device", device); SyncRepository.Meta(db, null, "enabled", "true"); return db;
        }
        using var a = Make(new string('a', 32)); using var b = Make(new string('b', 32)); using var c = Make(new string('c', 32));
        var bytes = Protocol.Utf8("A"); var content = "text:" + Protocol.Hash(bytes);
        void Copy(SqliteConnection db) { using var tx = db.BeginTransaction(); SyncRepository.LocalCapture(db, tx, content, bytes, 1); tx.Commit(); }
        void Receive(SqliteConnection db, IEnumerable<Change> events) { using var tx = db.BeginTransaction(); foreach (var e in events) SyncRepository.Apply(db, tx, e); tx.Commit(); }
        List<Change> All(SqliteConnection db) => SyncRepository.Changes(db, []);
        Copy(a); var first = All(a).Single(); Receive(b, [first]); Receive(c, [first]);
        Receive(b, [first]); check(All(b).Count == 1, "durable duplicate op idempotence");
        using (var tx = a.BeginTransaction()) { SyncRepository.LocalProperty(a, tx, content, true); tx.Commit(); }
        using (var tx = b.BeginTransaction()) { SyncRepository.LocalProperty(b, tx, content, false); tx.Commit(); }
        var ea = All(a); var eb = All(b); Receive(a, eb); Receive(b, ea); Receive(c, ea.AsEnumerable().Reverse()); Receive(c, eb.AsEnumerable().Reverse());
        check(!SyncRepository.Project(a, null, content)!.Favorite && !SyncRepository.Project(b, null, content)!.Favorite && !SyncRepository.Project(c, null, content)!.Favorite, "three-node concurrent favorite deterministic convergence");
        using (var tx = a.BeginTransaction()) { SyncRepository.LocalProperty(a, tx, content, null); tx.Commit(); }
        var delete = All(a).Single(e => e.Kind == "delete");
        using var offline = Make(new string('d', 32)); Receive(offline, [delete, first]);
        check(SyncRepository.Project(offline, null, content) is null, "delete-before-upsert cannot resurrect old lifecycle");
        Copy(a); var recreate = All(a).Last(e => e.Kind == "upsert"); Receive(offline, [recreate, delete]);
        check(SyncRepository.Project(offline, null, content) is not null && recreate.Lifecycles[0] != first.Lifecycles[0], "explicit recopy introduces independent surviving lifecycle");
        var before = All(a).Count;
        using (var tx = a.BeginTransaction()) { SyncRepository.LocalCapture(a, tx, "text:" + Protocol.Hash(Protocol.Utf8("rollback")), Protocol.Utf8("rollback"), 2); tx.Rollback(); }
        check(All(a).Count == before, "history transaction rollback also rolls back outbox and sequence");
        var conflict = first with { OpId = Protocol.Id() }; var rejected = false;
        try { Receive(b, [conflict]); } catch (InvalidDataException) { rejected = true; }
        check(rejected, "origin sequence conflict rejected atomically");
        using var gaps = Make(new string('e', 32)); Receive(gaps, [delete]); check(!SyncRepository.Cursors(gaps).ContainsKey(delete.OriginDeviceId), "cursor cannot jump over missing origin sequence");
        check(SyncRepository.Payload(a, first.PayloadHash!) is not null && SyncRepository.Payload(b, first.PayloadHash!) is null, "metadata log does not retain or implicitly transfer body");
    }
}
