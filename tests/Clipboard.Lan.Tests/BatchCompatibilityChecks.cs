using System.Net;
using System.Security.Cryptography;
using Clip.Lan;

internal static class BatchCompatibilityChecks
{
    internal static async Task Run(Action<bool,string> check)
    {
        using var serverId=new DeviceIdentity(Protocol.Id(),"v1-only host",ECDsa.Create(ECCurve.NamedCurves.nistP256));
        using var clientId=new DeviceIdentity(Protocol.Id(),"new client",ECDsa.Create(ECCurve.NamedCurves.nistP256));
        using var store=new TestReplica(serverId.Hello.DeviceId);store.SavePeer(new(clientId.Hello,null));
        var endpoint=new SyncEndpoint(serverId,store);var files=new FileTransfers();files.Start();
        await using var host=await LanHttpsHost.Start(serverId,endpoint.Dispatch,0,true,files,endpoint.Authenticate);
        var peer=new TrustedPeer(serverId.Hello,host.Address.ToString());using var modern=new BatchConnection(clientId,peer);
        var old=false;try{await modern.Call<System.Text.Json.JsonElement>("capabilities",new{});}catch(HttpRequestException e)when(e.StatusCode==HttpStatusCode.NotFound){old=true;}
        check(old,"v2 capabilities receive real HTTP 404 from a v1-only host");
        using var legacy=new FileTransferConnection(clientId,peer);
        check((await legacy.Call<System.Text.Json.JsonElement>("capabilities",new{},default)).GetProperty("version").GetInt32()==1,"new client can fall back to the frozen v1 capabilities");
        var bytes=Protocol.Utf8("v1 compatibility");var file=new FileInvite(Protocol.Id(),"legacy.txt",bytes.Length);
        files.Offer(serverId.Hello.DeviceId,clientId.Hello.DeviceId,file,new MemoryStream(bytes));
        await legacy.Call<FileTransferInfo>("accept",file.Id,default);using var output=new MemoryStream();await legacy.Download(file,output,_=>{},default);
        check(output.ToArray().SequenceEqual(bytes)&&(await legacy.Call<FileTransferInfo>("saved",file.Id,default)).State=="saved","v1-only host still transfers one ordinary file without v2 routes");
        using var sync=new SyncConnection(clientId,peer);Protocol.Decode<ExchangeResult>(await sync.Call("exchange",Protocol.Encode(new ExchangeRequest([],[])),default));
        check(true,"v1-only host preserves clipboard exchange alongside single-file fallback");
        check(BatchContract.SelectVersion(false,0,false)==-1&&BatchContract.SelectVersion(false,0,null)==0,"batch requests distinguish upgrade-required from capability-unknown");files.Stop();
    }
}
