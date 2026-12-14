using System.Net;
using System.Security.Cryptography;
using Clip.Lan;

internal static class BatchFailureChecks
{
    internal static async Task Run(Action<bool,string> check)
    {
        var root=Path.Combine(Path.GetTempPath(),"ClipBatchFailure",Protocol.Id());Directory.CreateDirectory(root);
        using var sender=new DeviceIdentity(Protocol.Id(),"fault sender",ECDsa.Create(ECCurve.NamedCurves.nistP256));
        using var receiver=new DeviceIdentity(Protocol.Id(),"fault receiver",ECDsa.Create(ECCurve.NamedCurves.nistP256));
        using var store=new TestReplica(sender.Hello.DeviceId);store.SavePeer(new(receiver.Hello,null));
        var endpoint=new SyncEndpoint(sender,store);var server=new BatchTransfers();server.Start();
        await using var host=await LanHttpsHost.Start(sender,endpoint.Dispatch,0,true,authenticate:endpoint.Authenticate,batches:server);
        using var client=new BatchConnection(receiver,new(sender.Hello,host.Address.ToString()));
        var payload=RandomNumberGenerator.GetBytes(2*1024*1024);
        try
        {
            foreach(var fault in new[]{"disconnect","disk-full"})
            {
                BatchItem[] items=Enumerable.Range(0,3).Select(i=>new BatchItem(Protocol.Id(),"file",$"{i}.bin",payload.Length)).ToArray();
                var summary=BatchContract.Summary(Protocol.Id(),items);var row=server.Offer(sender.Hello.DeviceId,receiver.Hello.DeviceId,summary,items,_=>new MemoryStream(payload));
                var key=new BatchRequest(summary.Id,summary.Digest);
                var target=Directory.CreateDirectory(Path.Combine(root,fault)).FullName;var folder=new BatchFolder(target,items);
                await client.Call<BatchStatus>("accept",key);
                for(var i=0;i<items.Length;i++)
                {
                    var item=items[i];using var destination=folder.Prepare(item);
                    if(i==1)
                    {
                        using var stop=new CancellationTokenSource();var rejected=false;
                        try {
                            var output=fault=="disk-full"?new FullDisk(destination.Stream):destination.Stream;
                            await client.Download(key with{Entry=item.Id},item.Size,output,bytes=>{if(fault=="disconnect"&&bytes>=65536)stop.Cancel();},stop.Token);
                        }catch(Exception e)when(e is IOException or HttpRequestException or OperationCanceledException){rejected=true;}
                        check(rejected,$"v2 injected {fault} interrupts only the current file");
                        await client.Call<BatchStatus>("entry-fail",key with{Entry=item.Id,Error=fault});
                    }
                    else
                    {
                        var result=await client.Download(key with{Entry=item.Id},item.Size,destination.Stream,_=>{},default);
                        for(var retry=0;server.Results(summary.Id).Single(x=>x.Id==item.Id).State=="transferring"&&retry<100;retry++)await Task.Delay(10);
                        destination.Commit();await client.Call<BatchStatus>("saved",key with{Entry=item.Id,Bytes=result.Bytes,Hash=result.Hash});
                    }
                }
                check(server.Snapshot().Single(x=>x.Task.Id==summary.Id).State=="partial",$"v2 {fault} yields partial result while independent files finish");
                check(Directory.GetFiles(target).Length==2&&!Directory.GetFiles(target,"*.part").Any(),$"v2 {fault} retains published files and removes unfinished temporary target");
                check(File.ReadAllBytes(folder.Mapping[items[0].Path]).SequenceEqual(payload)&&File.ReadAllBytes(folder.Mapping[items[2].Path]).SequenceEqual(payload),$"v2 {fault} leaves successful file bytes intact");
            }
            foreach(var action in new[]{"revoke","disable"})
            {
                var item=new BatchItem(Protocol.Id(),"file",action,1);var source=new PausedSource();var summary=BatchContract.Summary(Protocol.Id(),[item]);
                server.Offer(sender.Hello.DeviceId,receiver.Hello.DeviceId,summary,[item],_=>source);
                await client.Call<BatchStatus>("accept",new BatchRequest(summary.Id,summary.Digest));
                var streaming=client.Download(new(summary.Id,summary.Digest,item.Id),1,Stream.Null,_=>{},default);
                for(var i=0;i<100&&server.Results(summary.Id)[0].State!="transferring";i++)await Task.Delay(10);
                if(action=="revoke") { store.RemovePeer(receiver.Hello.DeviceId);server.RevokeExcept(new HashSet<string>(),sender.Hello.DeviceId); }
                else server.Stop();
                try{await streaming;}catch(Exception e)when(e is IOException or HttpRequestException or OperationCanceledException){}
                check(source.Disposed&&server.Snapshot().Single(x=>x.Task.Id==summary.Id).State=="cancelled",$"v2 {action} aborts the in-flight source and preserves cancellation");
                server.Start();store.SavePeer(new(receiver.Hello,null));
                var denied=false;try{await client.Download(new(summary.Id,summary.Digest,item.Id),1,Stream.Null,_=>{},default);}catch(HttpRequestException e)when(e.StatusCode==HttpStatusCode.BadRequest){denied=true;}
                check(denied,$"v2 {action} cannot resume the old invitation after reconnect");
            }
        }
        finally{server.Stop();Directory.Delete(root,true);}
    }
    private sealed class FullDisk(Stream inner):Stream
    {
        public override bool CanRead=>false;public override bool CanSeek=>false;public override bool CanWrite=>true;public override long Length=>throw new NotSupportedException();public override long Position{get=>0;set=>throw new NotSupportedException();}
        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer,CancellationToken token=default)=>throw new IOException("Simulated disk full");
        public override void Write(byte[] buffer,int offset,int count)=>throw new IOException("Simulated disk full");public override void Flush()=>inner.Flush();public override int Read(byte[] buffer,int offset,int count)=>throw new NotSupportedException();public override long Seek(long offset,SeekOrigin origin)=>throw new NotSupportedException();public override void SetLength(long value)=>throw new NotSupportedException();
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
