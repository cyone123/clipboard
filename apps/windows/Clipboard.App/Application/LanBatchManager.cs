using System.Collections.Concurrent;
using System.Net;
using Clip.Lan;

namespace Clip;

internal sealed partial class LanBatchManager
{
    private readonly DeviceIdentity identity;
    private readonly int fileConcurrency;
    private readonly HistoryRepository repository;
    private readonly ConcurrentDictionary<string,BatchStatus> incoming = new();
    private readonly ConcurrentDictionary<string,BatchItem[]> manifests = new();
    private readonly ConcurrentDictionary<string,BatchScan> sources = new();
    private readonly ConcurrentDictionary<string,BatchResult[]> details = new();
    private readonly ConcurrentDictionary<string,FolderRecord> folders = new();
    private readonly ConcurrentDictionary<string,string> savedPaths = new();
    private readonly ConcurrentDictionary<string,string> partials = new();
    private readonly ConcurrentDictionary<string,Receipt> receipts = new();
    private readonly ConcurrentDictionary<string,CancellationTokenSource> active = new();
    private readonly ConcurrentDictionary<string,bool> capabilities = new();
    private readonly object journalGate = new();
    private readonly ConcurrentDictionary<string,(long Time,long Bytes,double Speed)> rates = new();
    private sealed record FolderRecord(string Peer,string Directory,Dictionary<string,string> Mapping);
    private sealed record Receipt(string Peer,string Action,BatchRequest Request);
    private sealed record Journal(BatchJournal[] Server,BatchStatus[] Incoming,Dictionary<string,BatchItem[]> Manifests,Dictionary<string,BatchScan> Sources,Dictionary<string,BatchResult[]> Details,Dictionary<string,FolderRecord> Folders,Dictionary<string,string> Saved,Dictionary<string,string> Partials,Dictionary<string,Receipt> Receipts);
    internal BatchTransfers Server { get; } = new();
    internal event Action? Changed;
    private CancellationToken lifetime;
    internal string LocalId => identity.Hello.DeviceId;
    internal BatchStatus[] Rows => remote?.State.Transfers?.Batches ?? Server.Snapshot().Concat(incoming.Values).DistinctBy(x=>x.Task.Id).OrderByDescending(x=>x.ExpiresAt).ToArray();
    internal LanBatchManager(DeviceIdentity identity, HistoryRepository repository, int fileConcurrency=2)
    {
        this.identity=identity; this.repository=repository; this.fileConcurrency=fileConcurrency;
        var data=repository.GetSetting("file-transfer.v2-journal");
        if(data is not null)
        {
            var journal=Protocol.Decode<Journal>(data); Server.Restore(journal.Server);
            foreach(var row in journal.Incoming) incoming[row.Task.Id]=BatchContract.Terminal(row.State)?row:row with{State="interrupted"};
            foreach(var pair in journal.Manifests) manifests[pair.Key]=pair.Value;
            foreach(var pair in journal.Sources) sources[pair.Key]=pair.Value;
            foreach(var pair in journal.Details) details[pair.Key]=pair.Value.Select(r=>r.State is "pending" or "transferring" ? r with{State="failed",Error="进程中断，请重试失败项。"}:r).ToArray();
            foreach(var pair in journal.Folders) folders[pair.Key]=pair.Value;
            foreach(var pair in journal.Saved) savedPaths[pair.Key]=pair.Value;
            foreach(var pair in journal.Receipts) receipts[pair.Key]=pair.Value;
            foreach(var (id,path) in journal.Partials)
            {
                if(!Protocol.ValidId(id)||Path.GetFileName(path)!=$".clip-{id}.part") continue;
                try { File.Delete(path); } catch(IOException) { partials[id]=path; } catch(UnauthorizedAccessException) { partials[id]=path; }
            }
        }
        Server.Changed+=Notify; Server.Contact+=id=>capabilities[id]=true;
    }
    private void Persist()
    {
        Server.WithJournal(server => { lock(journalGate) repository.SetSetting("file-transfer.v2-journal",Protocol.Encode(new Journal(server,incoming.Values.ToArray(),new(manifests),new(sources),new(details),new(folders),new(savedPaths),new(partials),new(receipts)))); });
    }
    private void Notify() { Persist(); Changed?.Invoke(); }
    internal string Capability(TrustedPeer peer) => remote is not null ? remote.State.Transfers!.Capabilities.GetValueOrDefault(peer.Hello.DeviceId,"等待设备连接") : capabilities.TryGetValue(peer.Hello.DeviceId,out var supported) ? supported ? "支持批量传输" : "需要升级 Clip" : "等待设备连接";
    internal void ObserveVersion(string peer,bool v2) => capabilities[peer]=v2;
    internal bool Supported(TrustedPeer peer) => capabilities.GetValueOrDefault(peer.Hello.DeviceId);
    internal string Offer(BatchScan scan, TrustedPeer peer, string? retryOf=null)
    {
        if(remote is not null) return remote.Call<string>("batch.offer",new OfferBatch(scan,peer.Hello.DeviceId,retryOf));
        if (!Supported(peer)) throw new IOException(Capability(peer));
        if (scan.Errors.Length>0) throw new IOException(string.Join("\n",scan.Errors));
        if(lifetime.IsCancellationRequested || !repository.Peers().Any(p=>p.Hello.DeviceId==peer.Hello.DeviceId)) throw new IOException("LAN 已关闭或设备已取消配对。");
        var summary=BatchContract.Summary(Protocol.Id(),scan.Items,retryOf);
        sources[summary.Id]=scan; manifests[summary.Id]=scan.Items;
        Server.Offer(LocalId,peer.Hello.DeviceId,summary,scan.Items,scan.Open); Notify(); return summary.Id;
    }
    internal BatchScan RetryScan(BatchStatus row)
    {
        if(remote is not null) return remote.Call<BatchScan>("batch.retry",row.Task.Id);
        if(!sources.TryGetValue(row.Task.Id,out var original)) throw new IOException("来源授权不可用，请重新选择文件。");
        var failed=Details(row.Task.Id).Where(r=>r.State!="saved").Select(r=>r.Id).ToHashSet();
        var keep=original.Items.Where(i=>failed.Contains(i.Id)).Select(i=>i.Path).ToHashSet();
        foreach(var path in keep.ToArray()) { var parent=path; while(parent.Contains('/')) { parent=parent[..parent.LastIndexOf('/')];keep.Add(parent); } }
        var items=original.Items.Where(i=>keep.Contains(i.Path)).ToArray();
        if(items.Length==0) throw new IOException("没有需要重试的条目。");
        var refreshed=new Dictionary<string,BatchSource>();
        for(var i=0;i<items.Length;i++) if(items[i].Kind=="file")
        {
            var source=original.Sources[items[i].Id]; BatchFileSystem.NoLinks(source.Path);
            var info=new FileInfo(source.Path); if(!info.Exists) throw new IOException("来源已删除，请恢复文件或重新选择。");
            refreshed[items[i].Id]=new(source.Path,info.Length,info.LastWriteTimeUtc.Ticks);items[i]=items[i] with{Size=info.Length};
        }
        return new(items,refreshed,[]);
    }
    internal BatchResult[] Details(string id)
    {
        if(remote is not null) return remote.Call<BatchResult[]>("batch.details",id);
        var results=Server.Snapshot().Any(x=>x.Task.Id==id)?Server.Results(id):details.GetValueOrDefault(id)??[];
        return results.Select(x=>savedPaths.TryGetValue(id+"/"+x.Id,out var path)?x with{SavedPath=path}:x).ToArray();
    }
    internal BatchItem[] Items(string id) => remote is not null ? remote.Call<BatchItem[]>("batch.items",id) : manifests.GetValueOrDefault(id) ?? Server.Items(id);
    internal double Speed(string id)
    {
        if(remote is not null) return remote.Call<double>("batch.speed",id);
        var now=Environment.TickCount64;var total=Details(id).Sum(x=>x.Bytes);
        return rates.AddOrUpdate(id,(now,total,0),(_,old)=>now-old.Time<150?old:(now,total,Math.Max(0,(total-old.Bytes)*1000d/(now-old.Time)))).Speed;
    }
    internal async Task Load(BatchStatus row)
    {
        if(remote is not null) { await remote.CallAsync<bool>("batch.load",row.Task.Id); return; }
        if (Server.Snapshot().Any(x=>x.Task.Id==row.Task.Id)) { manifests[row.Task.Id]=Server.Items(row.Task.Id); return; }
        if(manifests.ContainsKey(row.Task.Id) && (BatchContract.Terminal(row.State)||active.ContainsKey(row.Task.Id))) return;
        var peer=repository.Peers().Single(p=>p.Hello.DeviceId==row.Sender);
        using var client=new BatchConnection(identity,peer);
        manifests[row.Task.Id]=await client.Manifest(row,lifetime); MergeDetails(row.Task.Id,await client.Details(row,lifetime));
    }
    private void MergeDetails(string id,BatchResult[] remote) => details.AddOrUpdate(id,remote,(_,local)=>remote.Select(r=>local.FirstOrDefault(l=>l.Id==r.Id&&l.State=="saved")??r).ToArray());
    internal async Task Run(CancellationToken token)
    {
        lifetime=token;
        try
        {
            while(!token.IsCancellationRequested)
            {
                var peers=repository.Peers(); Server.RevokeExcept(peers.Select(p=>p.Hello.DeviceId).ToHashSet(),LocalId);
                foreach(var row in incoming.Values.Where(r=>!peers.Any(p=>p.Hello.DeviceId==r.Sender)))
                { if(active.TryGetValue(row.Task.Id,out var stop)) stop.Cancel(); if(!BatchContract.Terminal(row.State)) incoming[row.Task.Id]=row with{State="cancelled"}; }
                await Task.WhenAll(peers.Where(p=>p.Address is not null&&p.Hello.ListenPort!=0).Select(p=>Poll(p,token)));
                Server.Sweep(); Changed?.Invoke(); await Task.Delay(1000,token);
            }
        }
        catch(OperationCanceledException) when(token.IsCancellationRequested) { }
        finally
        {
            foreach(var stop in active.Values) stop.Cancel();
            foreach(var row in incoming.Values.Where(x=>!BatchContract.Terminal(x.State))) incoming[row.Task.Id]=row with{State="cancelled"};
            Notify();
        }
    }
    private async Task Poll(TrustedPeer peer,CancellationToken token)
    {
        try
        {
            using var client=new BatchConnection(identity,peer);
            var caps=await client.Call<System.Text.Json.JsonElement>("capabilities",new{},token);
            Protocol.Require(caps.GetProperty("version").GetInt32()==2 && caps.GetProperty("receive").GetBoolean() && caps.GetProperty("send").GetBoolean());
            capabilities[peer.Hello.DeviceId]=true;
            foreach(var receipt in receipts.Where(x=>x.Value.Peer==peer.Hello.DeviceId)) await SendReceipt(client,receipt.Key,receipt.Value,token);
            var rows=await client.Call<BatchStatus[]>("list",new BatchList(),token);
            foreach(var row in rows.Where(x=>x.Recipient==LocalId))
            {
                var id=row.Task.Id;
                if(active.TryGetValue(id,out var operation))
                { if(row.State is "cancelled" or "failed" or "expired") operation.Cancel(); continue; }
                if(incoming.TryGetValue(id,out var old)&&old.State=="interrupted") continue;
                incoming[id]=row;
                if(manifests.ContainsKey(id) && (row.State=="accepted"||old?.State!=row.State)) MergeDetails(id,await client.Details(row,token));
            }
            Notify();
        }
        catch(HttpRequestException e) when(e.StatusCode==HttpStatusCode.NotFound) { capabilities[peer.Hello.DeviceId]=false; }
        catch(Exception) when(!token.IsCancellationRequested) { capabilities.TryRemove(peer.Hello.DeviceId,out _); }
    }
    private async Task SendReceipt(BatchConnection client,string id,Receipt receipt,CancellationToken token)
    {
        try { await client.Call<BatchStatus>(receipt.Action,receipt.Request,token); receipts.TryRemove(id,out _); Persist(); }
        catch(HttpRequestException e) when(e.StatusCode is HttpStatusCode.BadRequest or HttpStatusCode.Forbidden) { receipts.TryRemove(id,out _); Persist(); }
        catch(Exception) when(!token.IsCancellationRequested) { }
    }
    private BatchFolder Prepare(BatchStatus row,string directory)
    {
        FolderRecord? reuse=null;
        if(row.Task.RetryOf is {} previous && folders.TryGetValue(previous,out var old) && old.Peer==row.Sender && Path.GetFullPath(directory)==old.Directory) reuse=old;
        var folder=new BatchFolder(directory,Items(row.Task.Id),(id,path)=>{ savedPaths[row.Task.Id+"/"+id]=path; Persist(); },(id,path)=>{ if(path is null) partials.TryRemove(id,out _);else partials[id]=path;Persist(); },reuse?.Mapping);
        folders[row.Task.Id]=new(row.Sender,folder.DirectoryPath,folder.Mapping); Persist(); return folder;
    }
    internal async Task Decide(BatchStatus row,string action,string? directory=null)
    {
        if(remote is not null) { await remote.CallAsync<bool>("batch.decide",new TransferDecision(row.Task.Id,action,directory)); return; }
        var id=row.Task.Id;
        if(action=="cancel"&&active.TryGetValue(id,out var operation)) lock(operation) operation.Cancel();
        if(!incoming.ContainsKey(id))
        {
            if(action!="accept") { Server.Decision(id,action); return; }
            await Load(row); if(Server.Snapshot().Single(x=>x.Task.Id==id).State!="pending") return;
            var folder=Prepare(row,directory!); Server.Accept(id,folder.Prepare);
            foreach(var item in Items(id).Where(x=>x.Kind=="directory").OrderBy(x=>x.Path.Count(c=>c=='/')))
            {
                try { var path=folder.CreateDirectory(item); Server.LocalResult(id,new(item.Id,"saved",SavedPath:path)); }
                catch(Exception) { Server.LocalResult(id,new(item.Id,"failed",Error:"无法创建目录，请检查权限与空间。")); }
            }
            Notify(); return;
        }
        var peer=repository.Peers().Single(p=>p.Hello.DeviceId==row.Sender);
        using var client=new BatchConnection(identity,peer);
        var key=new BatchRequest(id,row.Task.Digest);
        if(action!="accept") { incoming[id]=await client.Call<BatchStatus>(action,key,lifetime); Notify(); return; }
        if(incoming[id].State!="pending") return;
        await Load(row); var target=Prepare(row,directory!);
        using var stop=CancellationTokenSource.CreateLinkedTokenSource(lifetime);
        if(!active.TryAdd(id,stop)) return;
        try
        {
            incoming[id]=await client.Call<BatchStatus>("accept",key,stop.Token); Notify();
            foreach(var item in Items(id).Where(x=>x.Kind=="directory").OrderBy(x=>x.Path.Count(c=>c=='/'))) await Receive(item,client);
            await Parallel.ForEachAsync(Items(id).Where(x=>x.Kind=="file"),new ParallelOptions{MaxDegreeOfParallelism=fileConcurrency,CancellationToken=stop.Token},async (item,_)=>
            { using var streamClient=new BatchConnection(identity,peer); await Receive(item,streamClient); });
            try { incoming[id]=await client.Call<BatchStatus>("finish",key,stop.Token); }
            catch(HttpRequestException) { incoming[id]=row with{State=BatchContract.Aggregate(Details(id))}; }
        }
        catch(OperationCanceledException) { incoming[id]=row with{State="cancelled"}; }
        catch(Exception) { incoming[id]=row with{State="failed"}; throw; }
        finally { active.TryRemove(id,out _); Notify(); }

        async Task Receive(BatchItem item,BatchConnection streamClient)
        {
            stop.Token.ThrowIfCancellationRequested(); var entry=key with{Entry=item.Id};
            try
            {
                long bytes=0; string? hash=null; var path=target.Mapping[item.Path];
                if(item.Kind=="directory") target.CreateDirectory(item);
                else
                {
                    using var file=target.Prepare(item);
                    var result=await streamClient.Download(entry,item.Size,file.Stream,b=>Progress(id,item.Id,b),stop.Token);
                    bytes=result.Bytes; hash=result.Hash;
                    var remote=await streamClient.Result(row,Items(id),item.Id,stop.Token);
                    for(var retry=0;remote.State=="transferring"&&retry<20;retry++)
                    { await Task.Delay(100,stop.Token); remote=await streamClient.Result(row,Items(id),item.Id,stop.Token); }
                    Protocol.Require(remote.Hash==hash&&remote.Bytes==bytes);
                    lock(stop) { stop.Token.ThrowIfCancellationRequested(); file.Commit(); }
                }
                UpdateResult(id,new(item.Id,"saved",bytes,SavedPath:path,Hash:hash));
                var receipt=new Receipt(peer.Hello.DeviceId,"saved",entry with{Bytes=bytes,Hash=hash});
                receipts[id+"/"+item.Id]=receipt; Persist(); await SendReceipt(streamClient,id+"/"+item.Id,receipt,stop.Token);
            }
            catch(Exception) when(!stop.IsCancellationRequested)
            {
                if(Details(id).Any(x=>x.Id==item.Id&&x.State=="saved")) return;
                const string error="来源改变、连接中断或保存失败，请检查来源、目录权限和空间。";
                UpdateResult(id,new(item.Id,"failed",Error:error));
                var receipt=new Receipt(peer.Hello.DeviceId,"entry-fail",entry with{Error=error});
                receipts[id+"/"+item.Id]=receipt; Persist(); await SendReceipt(streamClient,id+"/"+item.Id,receipt,stop.Token);
            }
        }
    }
    private void UpdateResult(string id,BatchResult result)
    { details.AddOrUpdate(id,[result],(_,rows)=>rows.Where(x=>x.Id!=result.Id).Append(result).ToArray()); Notify(); }
    private void Progress(string id,string entry,long bytes)
    {
        details.AddOrUpdate(id,[new(entry,"transferring",bytes)],(_,rows)=>rows.Where(x=>x.Id!=entry).Append(new(entry,"transferring",bytes)).ToArray());
        var now=Environment.TickCount64; var total=Details(id).Sum(x=>x.Bytes);
        rates.AddOrUpdate(id,(now,total,0),(_,old)=>now-old.Time<150?old:(now,total,(total-old.Bytes)*1000d/(now-old.Time)));
    }
}
