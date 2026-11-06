using Clip.Lan;

internal static class DavChecks
{
    public static async Task Run(Action<bool,string> check)
    {
        foreach(var fixture in System.Text.Json.JsonDocument.Parse(File.ReadAllText(Path.Combine(AppContext.BaseDirectory,"fixtures","webdav.v1.json"))).RootElement.EnumerateArray())
        {
            var valid=true; try { Protocol.Decode<DavBatch>(fixture.GetProperty("batch").GetRawText()).Validate(); } catch(Exception e) when(e is InvalidDataException or System.Text.Json.JsonException) { valid=false; }
            check(valid==fixture.GetProperty("valid").GetBoolean(),"WebDAV vector "+fixture.GetProperty("name").GetString());
        }
        await using var server=new DavTestServer(); await server.Start();
        using var client=new WebDavTransport(server.Root,"test","secret",server.Handler());
        await client.Probe(default); check(true,"WebDAV real TLS MKCOL/PUT/GET/MOVE/DELETE probe");
        using var wrong=new WebDavTransport(server.Root,"test","wrong",server.Handler());
        try { await wrong.Probe(default); throw new Exception("expected auth failure"); } catch(DavException e) { check(e.Status==401,"WebDAV bad credentials rejected without history"); }
        using var untrusted=new WebDavTransport(server.Root,"test","secret");
        try { await untrusted.Request("GET","metadata/protocol.json"); throw new Exception("expected TLS failure"); } catch(HttpRequestException) { check(true,"WebDAV uses system trust and rejects untrusted cert"); }
        var id=Protocol.Id(); await client.Ensure("streams/"+id,default);
        check((await client.Writers(default)).SequenceEqual(new[]{id}),"WebDAV bounded Depth1 discovery parses multistatus");
        await client.Publish("metadata/value",[1,2,3],false,default); await client.Publish("metadata/value",[1,2,3],false,default);
        try { await client.Publish("metadata/value",[4],false,default); throw new Exception("expected collision"); } catch(InvalidDataException) { check(true,"WebDAV immutable destination mismatch never overwritten"); }
        try { client.Resolve("../escape"); throw new Exception(); } catch(InvalidDataException) { check(true,"WebDAV root traversal rejected"); }
        server.FailMethod="GET"; server.FailStatus=429;
        try { await client.Request("GET","anything"); throw new Exception(); } catch(DavException e) { check(e.Status==429,"WebDAV rate errors retain status for scheduler"); }
        server.FailMethod="GET";server.FailStatus=302;server.RedirectTarget=server.Root+"leak";
        var calls=server.Requests.Count;try {await client.Request("GET","redirect");throw new Exception();}catch(DavException e){check(e.Status==302 && server.Requests.Count==calls+1,"WebDAV redirects never forward application credentials");}
        server.ListingOverride="<!DOCTYPE x [<!ENTITY external SYSTEM 'https://127.0.0.1/no-fetch'>]><D:multistatus xmlns:D='DAV:'>&external;</D:multistatus>";
        try {await client.Writers(default);throw new Exception();}catch(InvalidDataException){check(true,"WebDAV rejects XML DTD without external requests");}
        server.ListingOverride="<D:multistatus xmlns:D='DAV:'><D:response><D:href>https://other.example/streams/"+id+"/</D:href><D:propstat><D:prop><D:resourcetype><D:collection/></D:resourcetype></D:prop><D:status>HTTP/1.1 200 OK</D:status></D:propstat></D:response></D:multistatus>";
        try {await client.Writers(default);throw new Exception();}catch(InvalidDataException){check(true,"WebDAV listing cannot escape configured origin/root");}
    }
}
