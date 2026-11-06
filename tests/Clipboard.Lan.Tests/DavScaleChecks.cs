using Clip.Lan;

internal static class DavScaleChecks
{
    public static async Task Run(Action<bool,string> check)
    {
        await using var server=new DavTestServer(); await server.Start();
        using var a=new TestReplica(new string('e',32)); using var b=new TestReplica(new string('f',32));
        for(var i=0;i<800;i++) a.Copy("scale "+i);
        using var ta=new WebDavTransport(server.Root,"test","secret",server.Handler()); using var tb=new WebDavTransport(server.Root,"test","secret",server.Handler());
        await new WebDavEngine(a,ta,"scale",new string('e',32)).Run(); var receive=new WebDavEngine(b,tb,"scale",new string('f',32)); await receive.Run();
        check(b.Cursors().GetValueOrDefault(new string('e',32))==800 && b.MissingPayloads().Count==0,"WebDAV 800 distinct histories fully synchronize beyond provider listing limit");
        check(!server.Requests.Any(r=>r.StartsWith("PROPFIND ") && (r.Contains("/batches/") || r.Contains("/blobs/"))),"WebDAV scale reads never enumerate batch or blob collections");
        server.Corrupt("/dav/clipboard/v1/metadata/protocol.json",Protocol.Utf8(Protocol.Encode(new DavLibrary(1,Protocol.Id()))));
        try { await receive.Run(); throw new Exception("expected repository identity rejection"); } catch(InvalidDataException) { check(true,"WebDAV replaced repository cannot silently reuse cursors"); }
    }
}
