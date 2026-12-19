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
            await Loopback(service,db);
            await Host();
            return 0;
        }
        catch(Exception ex) { Console.Error.WriteLine(ex); return 1; }
        finally
        {
            SqliteConnection.ClearAllPools();
            if (Directory.Exists(Program.DataDirectory)) Directory.Delete(Program.DataDirectory,true);
        }
    }

    private static async Task Host()
    {
        using var child = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(
            Path.Combine(AppContext.BaseDirectory,"Clip.Sync.exe"), "--host-check")
            { UseShellExecute=false, RedirectStandardInput=true, RedirectStandardOutput=true })!;
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        try
        {
            Protocol.Require(await child.StandardOutput.ReadLineAsync(timeout.Token) == "ready");
            child.StandardInput.Close();
            await child.WaitForExitAsync(timeout.Token);
            Protocol.Require(child.ExitCode==0);
            Console.WriteLine("PASS: isolated LAN window initialization and shutdown on parent pipe close");
        }
        finally { if (!child.HasExited) child.Kill(); }
    }

    private static async Task Loopback(HistoryService service,SqliteConnection db)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var token = timeout.Token;
        var repo = service.Repository;
        using var server = DeviceIdentity.LoadWindows(Program.DataDirectory);
        repo.EnableLan(server.Hello.DeviceId);
        var endpoint = new SyncEndpoint(server,repo,Path.Combine(Program.DataDirectory,"incoming"),service.InstallLanAsync);
        await using var host = await LanHttpsHost.Start(server,endpoint.Dispatch,0,true);
        server.SetListenPort(host.Address.Port);
        var root = Path.Combine(Program.DataDirectory,"client");
        using var client = DeviceIdentity.LoadWindows(root);
        var remote = new HistoryRepository(root);
        remote.EnableLan(client.Hello.DeviceId);
        endpoint.OpenPairing();
        using var pair = new PairingClient(client,host.Address.AbsoluteUri);
        await pair.Start(token);
        Protocol.Require(endpoint.PairCode == pair.Code);
        endpoint.ConfirmPairing(pair.Code);
        Protocol.Require(await pair.Confirm(token));
        var trusted = new TrustedPeer(pair.Server!,pair.Address);
        remote.SavePeer(trusted);
        using var connection = new SyncConnection(client,trusted);
        var text = "LAN loopback 🦀";
        var hash = Protocol.Hash(Protocol.Utf8(text));
        remote.Upsert("text:"+hash,"text",text,null,null,0,0,0,null,"original",null);
        var cursors = await connection.Exchange(remote,[],false,token);
        await service.Flush();
        var id = repo.LocalId("text:"+hash);
        Protocol.Require(id != null);
        using var star = Command(db,null,"UPDATE history SET favorite=1 WHERE id=$id",("$id",id));
        star.ExecuteNonQuery();
        await service.Flush();
        await connection.Exchange(remote,cursors,false,token);
        Protocol.Require(remote.ActiveLanItem("text:"+hash)!.Favorite);
        var asset = repo.ActiveLanAsset("text:"+hash)!;
        var read = await connection.ReadRange(hash,0,Protocol.ChunkSize,token);
        Protocol.Require(read!.SequenceEqual(Protocol.Utf8(text)));
        endpoint.Realtime.Local(server.Hello.DeviceId,asset);
        async Task<RealtimeResult> Live(bool baseline) => Protocol.Decode<RealtimeResult>(
            await connection.Call("realtime",Protocol.Encode(new RealtimeRequest(baseline,null,null)),token));
        Protocol.Require((await Live(true)).Message == null);
        Protocol.Require((await Live(false)).Message?.Asset.ContentId == asset.ContentId);

        using var picture = new Bitmap(7,4);
        using var data = new MemoryStream();
        picture.Save(data,System.Drawing.Imaging.ImageFormat.Png);
        var image = await new ImageStore(root).ImportAsync(data.ToArray(),"PNG");
        remote.Upsert("image:"+image.Hash,"image",null,image.Hash,image.Mime,image.Width,image.Height,image.Bytes,"PNG","original",null);
        await connection.Exchange(remote,repo.Cursors(),false,token);
        await service.Flush();
        using var imported = Command(db,null,"SELECT png FROM history WHERE thumb IS NOT NULL");
        Protocol.Require(imported.ExecuteScalar() is byte[] png && png.SequenceEqual(data.ToArray()));
        using var recopy = Command(db,null,"UPDATE history SET revision=revision+1 WHERE png IS NOT NULL");
        recopy.ExecuteNonQuery();
        string? live = null;
        service.ExternalCaptured += value => live = value;
        await service.Flush(true);
        Protocol.Require(live == "image:"+image.Hash);
        Protocol.Require(repo.ReadPayload(image.Hash,0,Protocol.ChunkSize)!.SequenceEqual(data.ToArray()));
        repo.RemovePeer(client.Hello.DeviceId);
        Protocol.Require(!repo.Peers().Any());
        Console.WriteLine("PASS: HTTPS pairing, text and PNG exchange, favorite, realtime baseline, revocation");
    }
}
