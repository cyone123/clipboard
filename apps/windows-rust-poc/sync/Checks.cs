using Clip.Lan;
using Microsoft.Data.Sqlite;
using static Clip.Lan.SyncRepository;

namespace Clip;

internal static class Checks
{
    internal static async Task<int> Run()
    {
        try
        {
            var service = new HistoryService();
            var repo = service.Repository;
            using var db = new SqliteConnection("Data Source=" + Path.Combine(Program.DataDirectory, "history.sqlite3"));
            db.Open();
            void Execute(string sql) { using var cmd = Command(db,null,sql); cmd.ExecuteNonQuery(); }
            Execute(File.ReadAllText(Path.Combine(AppContext.BaseDirectory,"history.sql")));
            var bytes = Protocol.Utf8("同步 🦀");
            var hash = Protocol.Hash(bytes);
            var content = "text:" + hash;
            Execute($"INSERT INTO history(digest,body,title,source,detail,captured,revision) VALUES(X'{hash}','同步 🦀','test','local','',unixepoch(),1)");
            await service.Flush();
            Protocol.Require(repo.Changes([]).Count == 0);
            repo.EnableLan(Protocol.Id());
            await service.Flush();
            Protocol.Require(repo.ReadPayload(hash,0,bytes.Length)!.SequenceEqual(bytes));
            Execute("UPDATE history SET favorite=1");
            await service.Flush();
            Protocol.Require(repo.ActiveLanItem(content)!.Favorite);
            Execute("UPDATE history SET removed=1");
            await service.Flush();
            Protocol.Require(repo.ActiveLanItem(content)==null);
            Execute("UPDATE history SET removed=0");
            await service.Flush();
            Protocol.Require(repo.ActiveLanItem(content)!.Favorite);
            var other = new HistoryRepository(Path.Combine(Program.DataDirectory,"second"));
            other.EnableLan(Protocol.Id());
            other.Receive(repo.Changes([]));
            other.StoreText(hash,bytes);
            var remote = other.ActiveLanItem(content)!;
            other.SetFavorite([remote.Id],false);
            repo.Receive(other.Changes(repo.Cursors()));
            await service.Flush();
            using var star = Command(db,null,"SELECT favorite FROM history");
            Protocol.Require((long)star.ExecuteScalar()! == 0);
            other.Delete([remote.Id]);
            repo.Receive(other.Changes(repo.Cursors()));
            await service.Flush();
            Protocol.Require(repo.LocalId(content)==null);
            var text = "from remote";
            bytes = Protocol.Utf8(text);
            hash = Protocol.Hash(bytes);
            other.Upsert("text:"+hash,"text",text,null,null,0,0,0,null,"original",null);
            repo.Receive(other.Changes(repo.Cursors()));
            await service.Flush();
            Protocol.Require(repo.LocalId("text:"+hash)==null);
            repo.StoreText(hash,bytes);
            await service.Flush();
            Protocol.Require(repo.LocalId("text:"+hash)!=null);
            Protocol.Require(repo.Changes(other.Cursors()).Count==0);
            Console.WriteLine("PASS: consent, seed, favorite, undo, remote delete, late payload, no echo");
            return 0;
        }
        catch(Exception ex) { Console.Error.WriteLine(ex); return 1; }
        finally
        {
            SqliteConnection.ClearAllPools();
            if (Directory.Exists(Program.DataDirectory)) Directory.Delete(Program.DataDirectory,true);
        }
    }
}
