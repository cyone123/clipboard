using System.Net;
using System.Security.Cryptography;
using Clip.Lan;

internal static class BatchBoundaryChecks
{
    internal static async Task Run(Action<bool,string> check)
    {
        using var sender=new DeviceIdentity(Protocol.Id(),"boundary sender",ECDsa.Create(ECCurve.NamedCurves.nistP256));
        using var receiver=new DeviceIdentity(Protocol.Id(),"boundary receiver",ECDsa.Create(ECCurve.NamedCurves.nistP256));
        using var store=new TestReplica(sender.Hello.DeviceId);store.SavePeer(new(receiver.Hello,null));
        var endpoint=new SyncEndpoint(sender,store);var server=new BatchTransfers();server.Start();
        await using var host=await LanHttpsHost.Start(sender,endpoint.Dispatch,0,true,authenticate:endpoint.Authenticate,batches:server);
        using var client=new BatchConnection(receiver,new(sender.Hello,host.Address.ToString()));
        async Task<bool> Denied(Func<Task> action) { try { await action();return false; }catch(HttpRequestException e)when(e.StatusCode is HttpStatusCode.BadRequest or HttpStatusCode.RequestEntityTooLarge){return true;} }
        var entries=Enumerable.Range(0,10000).Select(i=>new BatchItem(i.ToString("x32"),"file",$"entry-{i:D5}",0)).ToArray();
        var summary=BatchContract.Summary(Protocol.Id(),entries);
        var limit=server.Offer(sender.Hello.DeviceId,receiver.Hello.DeviceId,summary,entries,_=>Stream.Null);
        check((await client.Manifest(limit,default)).SequenceEqual(entries),"v2 HTTPS 10000-entry / 79-page boundary preserves every entry and digest");
        await client.Call<BatchStatus>("cancel",new BatchRequest(summary.Id,summary.Digest));
        check(await Denied(()=>client.Call<BatchStatus>("offer",summary with{Id=Protocol.Id(),Count=10001})),"v2 HTTPS offer rejects 10001 entries before becoming visible");
        var id=Protocol.Id();var staged=summary with{Id=id,Count=128,Files=128};
        await client.Call<BatchStatus>("offer",staged);
        check(!(await client.Call<BatchStatus[]>("list",new BatchList())).Any(x=>x.Task.Id==id),"v2 incomplete staged manifest is absent from invitation lists");
        var largePage=new BatchPage(id,staged.Digest,0,Enumerable.Range(0,128).Select(i=>new BatchItem(i.ToString("x32"),"file",new string('a',4000)+i,0)).ToArray());
        check(await Denied(()=>client.Call<BatchStatus>("manifest-put",largePage)),"v2 HTTPS enforces 256 KiB manifest-page budget");
        check(await Denied(()=>client.Call<BatchStatus>("commit",new BatchRequest(id,staged.Digest))),"v2 incomplete commit is rejected without publishing an invitation");
        using var outsider=new DeviceIdentity(Protocol.Id(),"unrelated paired peer",ECDsa.Create(ECCurve.NamedCurves.nistP256));store.SavePeer(new(outsider.Hello,null));
        using var foreign=new BatchConnection(outsider,new(sender.Hello,host.Address.ToString()));
        var forbidden=false;try{await foreign.Call<BatchPage>("manifest",new BatchRequest(summary.Id,summary.Digest));}catch(HttpRequestException e)when(e.StatusCode==HttpStatusCode.Forbidden){forbidden=true;}
        check(forbidden,"v2 real HTTPS denies an unrelated paired identity access to another task manifest");
        var scopedItem=new BatchItem(Protocol.Id(),"file","scoped",0);var scopedSummary=BatchContract.Summary(Protocol.Id(),[scopedItem]);var opened=0;
        server.Offer(sender.Hello.DeviceId,receiver.Hello.DeviceId,scopedSummary,[scopedItem],_=>{opened++;return Stream.Null;});
        await client.Call<BatchStatus>("accept",new BatchRequest(scopedSummary.Id,scopedSummary.Digest));
        check(await Denied(()=>client.Download(new(scopedSummary.Id,scopedSummary.Digest,entries[9999].Id),0,Stream.Null,_=>{},default))&&opened==0,"v2 real HTTPS cannot borrow an entry ID from a different task");
        await client.Call<BatchStatus>("cancel",new BatchRequest(scopedSummary.Id,scopedSummary.Digest));
        var longItems=new[]{new BatchItem(Protocol.Id(),"file","large.bin",(1L<<30)+1)};
        check(BatchContract.Summary(Protocol.Id(),longItems).KnownBytes==(1L<<30)+1,"v2 file size and byte totals exceed 1 GiB without truncation");
        var fake=new MemoryStream(new byte[65536]);
        try { using var stop=new CancellationTokenSource();await BatchTransfers.Copy(fake,Stream.Null,65537,stop,_=>{});check(false,"truncated"); }catch(InvalidDataException){check(true,"v2 short stream cannot pass declared-length validation");}
        server.Stop();
    }
}
