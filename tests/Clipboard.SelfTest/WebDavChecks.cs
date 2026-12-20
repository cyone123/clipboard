using Clip;
using Clip.Lan;

internal static class WebDavChecks
{
    private sealed class Clipboard : IClipboardCapture
    {
        public uint CurrentSequence=>0;
        public int MaxImageBytes {get;set;}
        public ClipboardPayload? Read(int maxPayloadBytes, bool captureFiles = false)=>throw new Exception("WebDAV must not read system clipboard");
    }
    private sealed class Credentials : IDavCredentials
    {
        private readonly Dictionary<string,(string,string)> values=[];
        public (string User,string Password)? Load(string p)=>values.TryGetValue(p,out var value)?value:null;
        public void Save(string p,string u,string s)=>values[p]=(u,s);
        public void Delete(string p)=>values.Remove(p);
    }
    public static async Task Run(Action<bool,string> check)
    {
        await using var server=new DavTestServer { RejectEndpointCreation=true, RejectMoveOverwrite=true }; await server.Start();
        var root=Path.Combine(Path.GetTempPath(),"ClipDavWindows",Protocol.Id());
        var a=new HistoryRepository(Path.Combine(root,"a")); var b=new HistoryRepository(Path.Combine(root,"b"));
        var sa=new HistoryService(new Clipboard(),a,new ImageStore(Path.Combine(root,"a")),disableCapture:true);
        var sb=new HistoryService(new Clipboard(),b,new ImageStore(Path.Combine(root,"b")),disableCapture:true);
        await using var la=new LanManager(sa,Path.Combine(root,"a"),true); await using var lb=new LanManager(sb,Path.Combine(root,"b"),true);
        await using var da=new WebDavManager(sa,la,new Credentials(),(r,u,p)=>new(r,u,p,server.Handler()));
        await using var db=new WebDavManager(sb,lb,new Credentials(),(r,u,p)=>new(r,u,p,server.Handler()));
        await da.Coordinator.Select(SyncChannel.Lan); check(la.Enabled,"Windows isolated LAN starts through coordinator");
        await da.Coordinator.Select(SyncChannel.WebDav); check(!la.Enabled,"Windows channel switch stops LAN endpoint before WebDAV");
        await db.Coordinator.Select(SyncChannel.WebDav);
        var before=server.Requests.Count;
        await da.Configure(server.Root,"windows","test","secret"); await db.Configure(server.Root,"windows","test","secret");
        check(server.Requests.Count==before,"Windows saved WebDAV configuration is manual by default");
        var endpoint=new Uri(new Uri(server.Root),"/dav").AbsoluteUri;
        await da.Probe(endpoint,"clipboard/v1/windows","test","wrong");
        check(da.Status.Contains("PROPFIND HTTP 401") && a.DavGet(da.Profile,"blocked")=="false","Windows incorrect test password leaves saved profile enabled");
        server.FailMethod="MKCOL"; server.FailStatus=403;
        await da.Probe(endpoint,"clipboard/v1/windows","test","");
        check(da.Status.Contains("MKCOL HTTP 403") && da.Status.Contains("创建目录"),"Windows reports directory permission failure separately");
        a.DavWrite(da.Profile,new(){["blocked"]="true"});
        await da.Probe(endpoint,"clipboard/v1/windows","test","");
        check(da.Status.Contains("连接测试通过") && a.DavGet(da.Profile,"blocked")=="false","Windows successful stored credential probe resumes sync");
        check(server.Requests.Take(4).SequenceEqual(new[]{"PROPFIND /dav","PROPFIND /dav/clipboard","PROPFIND /dav/clipboard/v1","PROPFIND /dav/clipboard/v1/windows"}) &&
              !server.Requests.Contains("MKCOL /dav") && server.Requests.Contains("MKCOL /dav/clipboard/v1/windows"),"Windows only creates missing folders below the service endpoint");
        var text=a.UpsertText("Windows WebDAV",null); a.SetFavorite([text.Id],true);
        await da.Sync(); await db.Sync(); check(b.Search().Single().Text==text.Text && b.Search().Single().Favorite,"Windows actual repositories materialize cloud text and favorite");
        foreach(var name in new[]{"transparent.png","rotated.jpg","static.webp"}) {
            var bytes=File.ReadAllBytes(Path.Combine(Environment.CurrentDirectory,"apps/android/app/src/test/resources/images",name)); var image=await sa.Images.ImportAsync(bytes,"test");
            a.Upsert("image:"+image.Hash,"image",null,image.Hash,image.Mime,image.Width,image.Height,image.Bytes,"test","original",null);
            await da.Sync(); await db.Sync();
            check(File.ReadAllBytes(sb.Images.OriginalPath(image.Hash)).SequenceEqual(bytes) && b.ActiveLanItem("image:"+image.Hash) is not null,"Windows WebDAV native decode/materialization "+name);
        }
        var missingHash=Protocol.Hash(Protocol.Utf8("missing cloud image"));a.Upsert("image:"+missingHash,"image",null,missingHash,"image/png",1,1,26L*1024*1024,"test","original",null);
        await da.Sync();
        check(da.Status.Contains("正文未完成"),"Windows missing or oversized upload is visible on source device: "+da.Status);
        a.Delete([text.Id]); await da.Sync(); await db.Sync(); check(!b.Search().Any(i=>i.Kind=="text"),"Windows WebDAV delete materializes without touching queue");
        var events=a.Changes([]).Count; await da.Coordinator.Select(SyncChannel.Lan); check(la.Enabled && a.Changes([]).Count==events,"Windows switching back to LAN preserves event identities");
        await da.Coordinator.Select(SyncChannel.Off); check(a.GetQueueState().Count==0 && b.GetQueueState().Count==0,"Windows WebDAV does not enqueue or change clipboard");
        var saved=a.Changes([]).Count;
        using(var connection=new Microsoft.Data.Sqlite.SqliteConnection($"Data Source={Path.Combine(root,"a","history.db")}")) {
            connection.Open();using var command=connection.CreateCommand();command.CommandText="DROP TABLE dav_state; PRAGMA user_version=5";command.ExecuteNonQuery();
        }
        var upgraded=new HistoryRepository(Path.Combine(root,"a"));
        check(upgraded.Changes([]).Count==saved && upgraded.Search().Count==a.Search().Count,"Windows v5 with existing LAN history upgrades without rebuilding events");
        await sa.DrainAsync(); await sb.DrainAsync();
    }
}
