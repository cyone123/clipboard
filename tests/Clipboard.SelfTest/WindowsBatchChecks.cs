using Clip;
using Clip.Lan;
using System.Security.Cryptography;

internal static class WindowsBatchChecks
{
    internal static async Task Run(Action<bool,string> check)
    {
        var root=Path.Combine(Path.GetTempPath(),"ClipBatchCheck",Protocol.Id());
        var source=Directory.CreateDirectory(Path.Combine(root,"source","资料")).FullName;
        var target=Directory.CreateDirectory(Path.Combine(root,"target")).FullName;
        using var senderId=new DeviceIdentity(Protocol.Id(),"batch sender",ECDsa.Create(ECCurve.NamedCurves.nistP256));senderId.SetListenPort(Protocol.Port);
        using var receiverId=new DeviceIdentity(Protocol.Id(),"batch receiver",ECDsa.Create(ECCurve.NamedCurves.nistP256));receiverId.SetListenPort(Protocol.Port);
        var senderStore=new HistoryRepository(Path.Combine(root,"sender"));var receiverStore=new HistoryRepository(Path.Combine(root,"receiver"));
        var sender=new LanBatchManager(senderId,senderStore);var receiver=new LanBatchManager(receiverId,receiverStore);
        sender.Server.Start();receiver.Server.Start();
        var endpoint=new SyncEndpoint(senderId,senderStore);
        await using var host=await LanHttpsHost.Start(senderId,endpoint.Dispatch,0,true,authenticate:endpoint.Authenticate,batches:sender.Server);
        var peer=new TrustedPeer(receiverId.Hello,null);senderStore.SavePeer(peer);receiverStore.SavePeer(new(senderId.Hello,host.Address.ToString()));
        using var stop=new CancellationTokenSource(TimeSpan.FromSeconds(90));
        var senderJob=sender.Run(stop.Token);var receiverJob=receiver.Run(stop.Token);
        try
        {
            for(var i=0;i<100;i++) File.WriteAllText(Path.Combine(source,$"{i}.txt"),$"content {i}");
            var scan=BatchFileSystem.Scan([source],stop.Token);
            for(var i=0;!sender.Supported(peer)&&i<100;i++) await Task.Delay(50,stop.Token);
            var id=sender.Offer(scan,peer);
            File.Delete(Path.Combine(source,"10.txt"));File.Delete(Path.Combine(source,"70.txt"));
            async Task<BatchStatus> Invite(string task)
            {
                for(var i=0;i<200;i++) { var row=receiver.Rows.FirstOrDefault(r=>r.Task.Id==task);if(row is not null)return row;await Task.Delay(50,stop.Token); }
                throw new Exception("batch invitation timeout");
            }
            await receiver.Decide(await Invite(id),"accept",target);
            var first=sender.Rows.Single(x=>x.Task.Id==id);
            check(first.State=="partial"&&sender.Details(id).Count(x=>x.State=="saved")==99&&sender.Details(id).Count(x=>x.State=="failed")==2,"Windows v2 bounded batch isolates two failed sources while 98 files save");
            check(Directory.GetFiles(Path.Combine(target,"资料")).Length==98,"Windows v2 partial batch publishes exactly 98 files");
            File.WriteAllText(Path.Combine(source,"10.txt"),"content 10");File.WriteAllText(Path.Combine(source,"70.txt"),"content 70");
            var retry=sender.RetryScan(first);
            check(retry.Items.Count(x=>x.Kind=="file")==2&&retry.Items.Count(x=>x.Kind=="directory")==1,"Windows v2 retry contains only two failures and necessary parent");
            var retryId=sender.Offer(retry,peer,id);
            await receiver.Decide(await Invite(retryId),"accept",target);
            check(sender.Rows.Single(x=>x.Task.Id==retryId).State=="saved"&&Directory.GetFiles(Path.Combine(target,"资料")).Length==100&&Directory.GetDirectories(target).Length==1,"Windows v2 linked retry reuses original tree with exactly 100 files");
            check(Enumerable.Range(0,100).All(i=>File.ReadAllText(Path.Combine(source,$"{i}.txt"))==File.ReadAllText(Path.Combine(target,"资料",$"{i}.txt"))),"Windows v2 recovered 100-file tree preserves every file byte");
            check(!Directory.GetFiles(target,"*.part",SearchOption.AllDirectories).Any(),"Windows v2 bounded transfers clean every temporary file");
            var restored=new LanBatchManager(receiverId,receiverStore);
            check(restored.Rows.Any(x=>x.Task.Id==retryId&&x.State=="saved")&&restored.Details(retryId).All(x=>x.SavedPath is not null),"Windows v2 restart retains task results and actual save locations");
            var pending=sender.Offer(BatchFileSystem.Scan([source],stop.Token),peer);
            var reopened=new LanBatchManager(senderId,senderStore);
            check(reopened.Rows.Single(x=>x.Task.Id==pending).State=="interrupted","Windows v2 restart marks in-flight tasks interrupted without scheduling writes");
            var rejected=await Invite(pending);await receiver.Decide(rejected,"reject");
            check(sender.Rows.Single(x=>x.Task.Id==pending).State=="rejected","Windows v2 reject has a distinct terminal result");
        }
        finally { stop.Cancel();await Task.WhenAll(senderJob,receiverJob);sender.Server.Stop();receiver.Server.Stop(); }
    }
}
