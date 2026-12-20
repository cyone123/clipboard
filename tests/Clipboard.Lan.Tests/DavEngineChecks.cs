using Clip.Lan;

internal static class DavEngineChecks
{
    public static async Task Run(Action<bool,string> check)
    {
        await using var server=new DavTestServer(); await server.Start();
        using var a=new TestReplica(new string('a',32)); using var b=new TestReplica(new string('b',32)); using var c=new TestReplica(new string('c',32));
        using var ta=new WebDavTransport(server.Root,"test","secret",server.Handler()); using var tb=new WebDavTransport(server.Root,"test","secret",server.Handler()); using var tc=new WebDavTransport(server.Root,"test","secret",server.Handler());
        var ea=new WebDavEngine(a,ta,"cloud",new string('a',32)); var eb=new WebDavEngine(b,tb,"cloud",new string('b',32)); var ec=new WebDavEngine(c,tc,"cloud",new string('c',32));
        a.Copy("cloud A\r\n"); b.Copy("cloud B"); await ea.Run(); await eb.Run(); await ea.Run(); await ec.Run();
        check(a.Changes([]).Count==2 && b.Changes([]).Count==2 && c.Changes([]).Count==2,"WebDAV three isolated clients converge without regenerated origin events");
        foreach(var asset in a.Changes([])) check(c.ReadPayload(asset.PayloadHash!,0,262144)?.Length==asset.ByteSize,"WebDAV original text payload arrives by validated hash");
        var content=a.Changes([]).First().ContentId; a.Property(content,true); b.Property(content,false); await ea.Run(); await eb.Run(); await ea.Run();
        server.RejectMoveOverwrite=true;
        var before=a.DavGet("cloud","published");
        a.Copy("conditional head update");
        server.RejectNextMatch=true;
        try { await ea.Run(); throw new Exception("expected stale tag rejection"); }
        catch(DavException e) {
            check(e.Status==412 && e.Method=="PUT" && a.DavGet("cloud","published")==before && !string.IsNullOrEmpty(a.DavGet("cloud","pending")),
                "WebDAV stale tag preserves the frozen batch and published cursor");
        }
        await ea.Run(); await eb.Run();
        check(a.DavGet("cloud","pending")=="" && b.Changes([]).Count==a.Changes([]).Count,
            "WebDAV retries a MOVE 409 with conditional head PUT and resumes replication");
        server.RejectMoveOverwrite=false;
        a.Property(content,null); await ea.Run(); await eb.Run();
        var count=b.Changes([]).Count; await eb.Run(); check(b.Changes([]).Count==count,"WebDAV repeated journal replay is idempotent");
        a.Copy("cloud A\r\n"); await ea.Run(); await eb.Run(); check(a.Changes([]).Any(e=>e.Kind=="delete") && b.Changes([]).Count==a.Changes([]).Count,"WebDAV delete and explicit recopy preserve separate lifecycle events");
        a.Copy("interrupted publish"); server.FailMethod="MOVE";
        try { await ea.Run(); throw new Exception("expected interruption"); } catch(DavException) { }
        await ea.Run(); await eb.Run(); check(a.Changes([]).Count==b.Changes([]).Count,"WebDAV interrupted publish retries without duplicate events");
        var committed=long.Parse(a.DavGet("cloud","published")!); var id=new string('a',32);
        var path=$"/dav/clipboard/v1/streams/{id}/batches/{(committed-1)/256}/{committed}.json";
        using var d=new TestReplica(new string('d',32)); using var td=new WebDavTransport(server.Root,"test","secret",server.Handler()); var ed=new WebDavEngine(d,td,"cloud",new string('d',32));
        server.Corrupt(path,null); try { await ed.Run(); throw new Exception("expected gap"); } catch(InvalidDataException) { check(long.Parse(d.DavGet("cloud","read:"+id)??"0")<committed,"WebDAV missing committed batch cannot advance durable cursor"); }
    }
}
