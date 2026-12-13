using Clip.Lan;
using System.Net;
using System.Security.Cryptography;

internal static class BatchRecoveryChecks
{
    internal static async Task Run(Action<bool,string> check)
    {
        using var sender=new DeviceIdentity(Protocol.Id(),"recovery sender",ECDsa.Create(ECCurve.NamedCurves.nistP256));
        using var receiver=new DeviceIdentity(Protocol.Id(),"recovery receiver",ECDsa.Create(ECCurve.NamedCurves.nistP256));
        using var store=new TestReplica(sender.Hello.DeviceId);store.SavePeer(new(receiver.Hello,null));
        var endpoint=new SyncEndpoint(sender,store);long now=0;
        var batches=new BatchTransfers(()=>now);batches.Start();
        await using var host=await LanHttpsHost.Start(sender,endpoint.Dispatch,0,true,authenticate:endpoint.Authenticate,batches:batches);
        using var client=new BatchConnection(receiver,new(sender.Hello,host.Address.ToString()));
        BatchStatus Offer(BatchItem[] items,Func<BatchItem,Stream> source) => batches.Offer(sender.Hello.DeviceId,receiver.Hello.DeviceId,BatchContract.Summary(Protocol.Id(),items),items,source);
        BatchRequest Key(BatchStatus row,string? entry=null) => new(row.Task.Id,row.Task.Digest,entry);
        async Task<bool> Denied(Func<Task> action) { try { await action();return false; }catch(HttpRequestException e)when(e.StatusCode==HttpStatusCode.BadRequest){return true;} }
        var expired=Offer([new(Protocol.Id(),"file","expire",0)],_=>throw new Exception("must not open"));
        now=600001;
        check(batches.Snapshot().Single(x=>x.Task.Id==expired.Task.Id).State=="expired"&&await Denied(()=>client.Call<BatchStatus>("accept",Key(expired))),"v2 expired invitation never opens sources");
        var idle=Offer([new(Protocol.Id(),"file","idle",0)],_=>Stream.Null);await client.Call<BatchStatus>("accept",Key(idle));now+=60001;
        check(batches.Snapshot().Single(x=>x.Task.Id==idle.Task.Id).State=="failed","v2 accepted task idle timeout is distinct from pending expiration");
        BatchItem[] empty=[new(Protocol.Id(),"directory","空",null)];var emptyTask=Offer(empty,_=>throw new Exception());
        await client.Call<BatchStatus>("accept",Key(emptyTask));await client.Call<BatchStatus>("saved",Key(emptyTask,empty[0].Id));
        check(batches.Snapshot().Single(x=>x.Task.Id==emptyTask.Task.Id).State=="saved","v2 pure empty-directory task completes without any byte stream");
        var bytes=Protocol.Utf8("receipt recovery");var opened=0;
        BatchItem[] receiptItems=[new(Protocol.Id(),"file","receipt.txt",bytes.Length)];var receiptTask=Offer(receiptItems,_=>{opened++;return new MemoryStream(bytes);});
        await client.Call<BatchStatus>("accept",Key(receiptTask));
        using var output=new MemoryStream();await client.Download(Key(receiptTask,receiptItems[0].Id),bytes.Length,output,_=>{},default);
        for(var i=0;batches.Results(receiptTask.Task.Id)[0].State=="transferring"&&i<100;i++)await Task.Delay(10);
        check(await Denied(()=>client.Download(Key(receiptTask,receiptItems[0].Id),bytes.Length,Stream.Null,_=>{},default))&&opened==1,"v2 lost receipt cannot reopen or redownload delivered file");
        var recovered=new BatchTransfers();recovered.Restore(batches.Export());recovered.Start();
        await using var recoveredHost=await LanHttpsHost.Start(sender,endpoint.Dispatch,0,true,authenticate:endpoint.Authenticate,batches:recovered);
        using var restoredClient=new BatchConnection(receiver,new(sender.Hello,recoveredHost.Address.ToString()));
        var ack=Key(receiptTask,receiptItems[0].Id) with{Bytes=bytes.Length,Hash=Protocol.Hash(bytes)};
        await restoredClient.Call<BatchStatus>("saved",ack);await restoredClient.Call<BatchStatus>("saved",ack);
        await restoredClient.Call<BatchStatus>("cancel",Key(receiptTask));
        check(recovered.Snapshot().Single(x=>x.Task.Id==receiptTask.Task.Id).State=="saved"&&opened==1,"v2 journal recovery resends only receipt and saved wins later cancel");
        check(await Denied(()=>restoredClient.Call<BatchStatus>("saved",ack with{Bytes=bytes.Length+1})),"v2 duplicate receipt must retain exact hash and byte declaration");
        BatchItem[] blocking=Enumerable.Range(0,3).Select(i=>new BatchItem(Protocol.Id(),"file",$"blocked-{i}",1)).ToArray();
        var blockers=new List<PausedSource>();var blocked=Offer(blocking,_=>{var stream=new PausedSource();lock(blockers)blockers.Add(stream);return stream;});
        await client.Call<BatchStatus>("accept",Key(blocked));
        var first=client.Download(Key(blocked,blocking[0].Id),1,Stream.Null,_=>{},default);
        var second=client.Download(Key(blocked,blocking[1].Id),1,Stream.Null,_=>{},default);
        for(var i=0;i<100&&batches.Results(blocked.Task.Id).Count(x=>x.State=="transferring")<2;i++)await Task.Delay(10);
        check(await Denied(()=>client.Download(Key(blocked,blocking[2].Id),1,Stream.Null,_=>{},default)),"v2 task admits at most two open file streams");
        batches.Decision(blocked.Task.Id,"cancel");
        foreach(var operation in new[]{first,second})try{await operation;}catch(Exception e)when(e is HttpRequestException or IOException or OperationCanceledException){}
        check(batches.Snapshot().Single(x=>x.Task.Id==blocked.Task.Id).State=="cancelled"&&blockers.All(x=>x.Disposed),"v2 cancellation aborts active streams and releases both sources");
        batches.Stop();recovered.Stop();
    }
    private sealed class PausedSource:Stream
    {
        public bool Disposed;
        public override bool CanRead=>true;public override bool CanSeek=>false;public override bool CanWrite=>false;public override long Length=>1;public override long Position{get=>0;set=>throw new NotSupportedException();}
        public override async ValueTask<int> ReadAsync(Memory<byte> buffer,CancellationToken token=default){await Task.Delay(Timeout.Infinite,token);return 0;}
        protected override void Dispose(bool disposing){Disposed=true;base.Dispose(disposing);}
        public override int Read(byte[] buffer,int offset,int count)=>throw new NotSupportedException();public override void Flush(){}public override long Seek(long offset,SeekOrigin origin)=>throw new NotSupportedException();public override void SetLength(long length)=>throw new NotSupportedException();public override void Write(byte[] buffer,int offset,int count)=>throw new NotSupportedException();
    }
}
