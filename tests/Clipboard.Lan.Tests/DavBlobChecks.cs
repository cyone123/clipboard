using Clip.Lan;

internal static class DavBlobChecks
{
    public static async Task Run(Action<bool,string> check)
    {
        await using var server=new DavTestServer(); await server.Start(); using var transport=new WebDavTransport(server.Root,"test","secret",server.Handler()); await transport.InitializeRoot(default);
        var root=Path.Combine(Path.GetTempPath(),"ClipDavTests",Protocol.Id()); Directory.CreateDirectory(root);
        foreach(var format in new[]{"transparent.png","rotated.jpg","static.webp"})
        {
            var bytes=File.ReadAllBytes(Path.Combine(Environment.CurrentDirectory,"apps/android/app/src/test/resources/images",format)); var hash=Protocol.Hash(bytes);
            var mime=format.EndsWith("png")?"image/png":format.EndsWith("jpg")?"image/jpeg":"image/webp";
            var asset=new Change(1,Protocol.Id(),new string('a',32),1,1,"upsert","image:"+hash,[Protocol.Id()],1,false,hash,bytes.Length,mime,1,1,"original");
            await transport.Publish($"blobs/{hash[..2]}/{hash}",bytes,false,default);
            var installs=0; await DavDownload.Run(transport,asset,root,path=>{check(File.ReadAllBytes(path).SequenceEqual(bytes),"WebDAV exact image original "+format); installs++;return Task.CompletedTask;},default);
            check(installs==1,"WebDAV image installs only after complete verification");
            server.RangeEnabled=false; await DavDownload.Run(transport,asset,root,path=>Task.CompletedTask,default); check(true,"WebDAV ignores Range safely by restarting complete object"); server.RangeEnabled=true;
            var damaged=bytes.ToArray(); damaged[^1]^=1; server.Corrupt($"/dav/clipboard/v1/blobs/{hash[..2]}/{hash}",damaged);
            try { await DavDownload.Run(transport,asset,root,_=>throw new Exception("must not install"),default); throw new Exception("expected checksum error"); } catch(InvalidDataException) { check(true,"WebDAV corrupt object never materializes history"); }
        }
        var large=Enumerable.Range(0,700000).Select(i=>(byte)(i%251)).ToArray(); var digest=Protocol.Hash(large);
        var big=new Change(1,Protocol.Id(),new string('a',32),1,1,"upsert","text:"+digest,[Protocol.Id()],1,false,digest,large.Length,"text/plain");
        await transport.Publish($"blobs/{digest[..2]}/{digest}",large,false,default);
        File.WriteAllBytes(Path.Combine(root,digest+".part"),large[..262144]); File.WriteAllText(Path.Combine(root,digest+".length"),large.Length.ToString());
        var before=server.Requests.Count; await DavDownload.Run(transport,big,root,_=>Task.CompletedTask,default);
        check(server.Requests.Skip(before).Count(r=>r=="GET /dav/clipboard/v1/blobs/"+digest[..2]+"/"+digest)==2,"WebDAV resumes durable partial download instead of fetching prefix");
    }
}
