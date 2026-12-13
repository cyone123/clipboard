using Clip.Lan;
using System.Net;
using System.Security.Cryptography;

internal static class BatchTransferChecks
{
    internal static async Task Run(Action<bool,string> check)
    {
        var root=Path.Combine(Path.GetTempPath(),"clip-batch-"+Protocol.Id()); Directory.CreateDirectory(root);
        try
        {
            var source=Path.Combine(root,"source"); var target=Path.Combine(root,"target"); Directory.CreateDirectory(source); Directory.CreateDirectory(target);
            Directory.CreateDirectory(Path.Combine(source,"资料","empty"));
            File.WriteAllBytes(Path.Combine(source,"资料","zero"),[]);
            File.WriteAllBytes(Path.Combine(source,"资料","中文.bin"),RandomNumberGenerator.GetBytes(800000));
            File.WriteAllText(Path.Combine(source,"loose.txt"),"current content");
            Directory.CreateDirectory(Path.Combine(target,"资料")); File.WriteAllText(Path.Combine(target,"资料","existing"),"keep");
            var scan=BatchFileSystem.Scan([Path.Combine(source,"资料"),Path.Combine(source,"资料","zero"),Path.Combine(source,"loose.txt")],default);
            check(scan.Errors.Length==0&&scan.Items.Length==5,"v2 scanner deduplicates selected descendants and retains empty directories");
            using var cancelled=new CancellationTokenSource(); cancelled.Cancel();
            try { BatchFileSystem.Scan([source],cancelled.Token); check(false,"cancel scan"); } catch(OperationCanceledException) { check(true,"v2 cancelling scan creates no manifest"); }
            using var sender=new DeviceIdentity(Protocol.Id(),"sender",ECDsa.Create(ECCurve.NamedCurves.nistP256));
            using var recipient=new DeviceIdentity(Protocol.Id(),"receiver",ECDsa.Create(ECCurve.NamedCurves.nistP256));
            using var store=new TestReplica(sender.Hello.DeviceId); store.SavePeer(new(recipient.Hello,null));
            var endpoint=new SyncEndpoint(sender,store); var batches=new BatchTransfers(); batches.Start();
            await using var host=await LanHttpsHost.Start(sender,endpoint.Dispatch,0,true,authenticate:endpoint.Authenticate,batches:batches);
            using var client=new BatchConnection(recipient,new(sender.Hello,host.Address.ToString()));
            var summary=BatchContract.Summary(Protocol.Id(),scan.Items);
            var row=batches.Offer(sender.Hello.DeviceId,recipient.Hello.DeviceId,summary,scan.Items,scan.Open);
            var key=new BatchRequest(summary.Id,summary.Digest);
            check((await client.Call<BatchStatus[]>("list",new BatchList())).Single().Task==summary || (await client.Call<BatchStatus[]>("list",new BatchList())).Length==1,"v2 HTTPS exactly one batch invitation");
            check((await client.Manifest(row,default)).SequenceEqual(scan.Items),"v2 HTTPS manifest roundtrip");
            try { await client.Download(key with{Entry=scan.Items.First(x=>x.Kind=="file").Id},0,Stream.Null,_=>{},default); check(false,"pending stream"); }
            catch(HttpRequestException e) when(e.StatusCode==HttpStatusCode.BadRequest) { check(true,"v2 HTTPS stream requires acceptance"); }
            var folder=new BatchFolder(target,scan.Items);
            await client.Call<BatchStatus>("accept",key);
            await client.Call<BatchStatus>("accept",key);
            foreach(var item in scan.Items)
            {
                var request=key with{Entry=item.Id}; long bytes=0; string? hash=null;
                if(item.Kind=="directory") folder.CreateDirectory(item);
                else
                {
                    using var file=folder.Prepare(item);
                    var result=await client.Download(request,item.Size,file.Stream,_=>{},default);bytes=result.Bytes;hash=result.Hash;
                    for(var retry=0;retry<50&&batches.Results(summary.Id).Single(x=>x.Id==item.Id).State=="transferring";retry++) await Task.Delay(10);
                    check(batches.Results(summary.Id).Single(x=>x.Id==item.Id).Hash==hash,"v2 streamed hash matches host");file.Commit();
                }
                await client.Call<BatchStatus>("saved",request with{Bytes=bytes,Hash=hash});
                await client.Call<BatchStatus>("saved",request with{Bytes=bytes,Hash=hash});
            }
            check((await client.Call<BatchStatus>("finish",key)).State=="saved","v2 task completes only after every receipt");
            check(Directory.Exists(Path.Combine(target,"资料 (1)","empty"))&&File.ReadAllText(Path.Combine(target,"资料","existing"))=="keep","v2 top-level mapping retains empty tree and leaves old directory intact");
            foreach(var item in scan.Items.Where(x=>x.Kind=="file")) check(Protocol.Hash(File.ReadAllBytes(scan.Sources[item.Id].Path))==Protocol.Hash(File.ReadAllBytes(folder.Mapping[item.Path])),"v2 published file SHA256 "+item.Path);
            var changed=BatchFileSystem.Scan([Path.Combine(source,"loose.txt")],default); File.WriteAllText(Path.Combine(source,"loose.txt"),"changed current version");
            try { changed.Open(changed.Items[0]);check(false,"source changed"); } catch(IOException) {check(true,"v2 frozen source metadata change detected");}
            using var notPaired=new DeviceIdentity(Protocol.Id(),"unpaired",ECDsa.Create(ECCurve.NamedCurves.nistP256));
            using var unpaired=new BatchConnection(notPaired,new(sender.Hello,host.Address.ToString()));
            try {await unpaired.Call<BatchStatus[]>("list",new BatchList());check(false,"unpaired");}catch(HttpRequestException e)when(e.StatusCode==HttpStatusCode.Forbidden){check(true,"v2 unpaired HTTPS denied");}
            var collisionItems=new[]{"CON","same?","same*","CASE","case"}.Select(name=>new BatchItem(Protocol.Id(),"file",name,0)).ToArray();
            var collisionFolder=new BatchFolder(target,collisionItems);
            check(collisionFolder.Mapping.Values.Distinct(StringComparer.OrdinalIgnoreCase).Count()==5&&Path.GetFileName(collisionFolder.Mapping["CON"])=="_CON","v2 platform reserved names and conversion/case collisions get distinct destinations");
            var other=Directory.CreateDirectory(Path.Combine(root,"other","资料")).FullName;File.WriteAllText(Path.Combine(other,"a"),"other source");
            var duplicateRoots=BatchFileSystem.Scan([Path.Combine(source,"资料"),other],default);
            check(duplicateRoots.Errors.Length==0&&duplicateRoots.Items.Count(x=>!x.Path.Contains('/'))==2,"v2 different source roots with the same name are both retained");
            try {
                var link=Path.Combine(root,"link");Directory.CreateSymbolicLink(link,source);
                var linked=BatchFileSystem.Scan([link],default);
                check(linked.Errors.Length==1&&linked.Items.Length==0,"v2 scanner never follows directory links");
                var refused=false;try{_ = new BatchFolder(link,collisionItems);}catch(IOException){refused=true;}
                check(refused,"v2 destination refuses an existing directory link");
                Directory.Delete(link);
            }catch(UnauthorizedAccessException){Console.WriteLine("SKIP v2 link creation requires Windows symlink privilege; source and destination checks remain implemented");}
            batches.Stop();
        }
        finally { Directory.Delete(root,true); }
    }
}
