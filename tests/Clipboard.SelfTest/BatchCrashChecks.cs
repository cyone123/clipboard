using System.Diagnostics;
using System.Security.Cryptography;
using Clip;
using Clip.Lan;

internal static class BatchCrashChecks
{
    private sealed record Ready(string Task,string ReceiverDirectory,string IdentityDirectory,string Target);
    internal static async Task Run(Action<bool,string> check)
    {
        var root=Path.Combine(Path.GetTempPath(),"ClipBatchCrash",Protocol.Id());Directory.CreateDirectory(root);
        var start=new ProcessStartInfo(Environment.ProcessPath!) { UseShellExecute=false,CreateNoWindow=true,RedirectStandardError=true,RedirectStandardOutput=true };
        if(Path.GetFileNameWithoutExtension(Environment.ProcessPath!).Equals("dotnet",StringComparison.OrdinalIgnoreCase)) start.ArgumentList.Add(typeof(BatchCrashChecks).Assembly.Location);
        start.ArgumentList.Add("--batch-crash-child");start.ArgumentList.Add(root);
        using var child=Process.Start(start)!;
        try
        {
            var marker=Path.Combine(root,"ready.json");
            for(var i=0;i<600&&!File.Exists(marker)&&!child.HasExited;i++)await Task.Delay(50);
            if(!File.Exists(marker))throw new Exception("Crash helper failed to stage a partial transfer: "+(child.HasExited?await child.StandardError.ReadToEndAsync():"timeout"));
            var ready=Protocol.Decode<Ready>(File.ReadAllText(marker));
            check(Directory.GetFiles(ready.Target,"*.part",SearchOption.AllDirectories).Any(),"v2 crash test reaches a real temporary target before terminating its helper");
            child.Kill(entireProcessTree:true);await child.WaitForExitAsync();
            var repository=new HistoryRepository(ready.ReceiverDirectory);using var identity=DeviceIdentity.LoadWindows(ready.IdentityDirectory);
            var recovered=new LanBatchManager(identity,repository);
            check(recovered.Rows.Single(x=>x.Task.Id==ready.Task).State=="interrupted","v2 actual process kill recovers task as interrupted without automatic resume");
            check(File.ReadAllText(Path.Combine(ready.Target,"sources","0.txt"))=="saved before crash","v2 actual process kill preserves the previously published file");
            check(!Directory.GetFiles(ready.Target,"*.part",SearchOption.AllDirectories).Any()&&!File.Exists(Path.Combine(ready.Target,"sources","1.bin")),"v2 restart removes interrupted temporary content and never publishes it");
        }
        finally { if(!child.HasExited){child.Kill(entireProcessTree:true);await child.WaitForExitAsync();} }
    }
    internal static async Task Child(string root)
    {
        var source=Directory.CreateDirectory(Path.Combine(root,"sources")).FullName;File.WriteAllText(Path.Combine(source,"0.txt"),"saved before crash");
        using(var file=File.Create(Path.Combine(source,"1.bin")))file.SetLength(1024*1024);
        var target=Directory.CreateDirectory(Path.Combine(root,"received")).FullName;
        var senderStore=new HistoryRepository(Path.Combine(root,"sender"));var receiverDirectory=Path.Combine(root,"receiver");var receiverStore=new HistoryRepository(receiverDirectory);
        using var senderId=new DeviceIdentity(Protocol.Id(),"crash sender",ECDsa.Create(ECCurve.NamedCurves.nistP256));senderId.SetListenPort(Protocol.Port);
        var identityDirectory=Path.Combine(root,"receiver-identity");using var receiverId=DeviceIdentity.LoadWindows(identityDirectory);receiverId.SetListenPort(Protocol.Port);
        var sender=new LanBatchManager(senderId,senderStore);var receiver=new LanBatchManager(receiverId,receiverStore);
        sender.Server.Start();receiver.Server.Start();var endpoint=new SyncEndpoint(senderId,senderStore);
        await using var host=await LanHttpsHost.Start(senderId,endpoint.Dispatch,0,true,authenticate:endpoint.Authenticate,batches:sender.Server);
        senderStore.SavePeer(new(receiverId.Hello,null));receiverStore.SavePeer(new(senderId.Hello,host.Address.ToString()));
        using var stop=new CancellationTokenSource(TimeSpan.FromMinutes(2));var senderJob=sender.Run(stop.Token);var receiverJob=receiver.Run(stop.Token);
        var scan=BatchFileSystem.Scan([source],stop.Token);var summary=BatchContract.Summary(Protocol.Id(),scan.Items);
        sender.Server.Offer(senderId.Hello.DeviceId,receiverId.Hello.DeviceId,summary,scan.Items,item=>item.Path.EndsWith("1.bin")?new PausedSource():scan.Open(item));
        BatchStatus? invite=null;while(invite is null){invite=receiver.Rows.FirstOrDefault(x=>x.Task.Id==summary.Id);await Task.Delay(25,stop.Token);}
        var operation=receiver.Decide(invite,"accept",target);
        while(!File.Exists(Path.Combine(target,"sources","0.txt"))||!Directory.GetFiles(target,"*.part",SearchOption.AllDirectories).Any(path=>new FileInfo(path).Length>0))await Task.Delay(25,stop.Token);
        File.WriteAllText(Path.Combine(root,"ready.tmp"),Protocol.Encode(new Ready(summary.Id,receiverDirectory,identityDirectory,target)));
        File.Move(Path.Combine(root,"ready.tmp"),Path.Combine(root,"ready.json"));
        await operation;throw new Exception("The crash helper should be terminated while its stream is pending");
    }
    private sealed class PausedSource:Stream
    {
        private int reads;
        public override bool CanRead=>true;public override bool CanSeek=>false;public override bool CanWrite=>false;public override long Length=>1024*1024;public override long Position{get=>0;set=>throw new NotSupportedException();}
        public override async ValueTask<int> ReadAsync(Memory<byte> buffer,CancellationToken token=default){if(reads++<2){buffer.Span.Fill(42);return buffer.Length;}await Task.Delay(Timeout.Infinite,token);return 0;}
        public override int Read(byte[] buffer,int offset,int count)=>throw new NotSupportedException();public override void Flush(){}public override long Seek(long offset,SeekOrigin origin)=>throw new NotSupportedException();public override void SetLength(long length)=>throw new NotSupportedException();public override void Write(byte[] buffer,int offset,int count)=>throw new NotSupportedException();
    }
}
