using Clip.Lan;
using Microsoft.Data.Sqlite;

internal static class DavStoreChecks
{
    public static async Task Run(Action<bool,string> check)
    {
        using var db=new SqliteConnection("Data Source=:memory:"); db.Open(); SyncRepository.Initialize(db);
        using(var tx=db.BeginTransaction()) { DavSql.Set(db,tx,"p","cursor","7"); }
        check(DavSql.Get(db,null,"p","cursor") is null,"WebDAV progress rolls back with transaction");
        using(var tx=db.BeginTransaction()) { DavSql.Set(db,tx,"p","cursor","7"); tx.Commit(); }
        check(DavSql.Get(db,null,"p","cursor")=="7" && DavSql.Get(db,null,"other","cursor") is null,"WebDAV profiles keep independent durable progress");
        var order=new List<string>(); var coordinator=new SyncCoordinator(c=>{order.Add("stop:"+c);return Task.CompletedTask;},c=>{order.Add("start:"+c);return Task.CompletedTask;},c=>order.Add("save:"+c));
        await coordinator.Select(SyncChannel.Lan); order.Clear(); await coordinator.Select(SyncChannel.WebDav);
        check(order.SequenceEqual(new[]{"stop:Lan","save:Off","start:WebDav","save:WebDav"}),"single channel coordinator stops previous before starting next");
        order.Clear(); await coordinator.Select(SyncChannel.WebDav); check(order.Count==0,"same channel selection does not restart or duplicate initialization");
    }
}
