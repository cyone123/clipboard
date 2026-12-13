using System.Collections.Concurrent;
using System.Net;
using Clip.Lan;

namespace Clip;

internal sealed class LanBatchManager
{
    private readonly DeviceIdentity identity;
    private readonly HistoryRepository repository;
    private readonly ConcurrentDictionary<string,BatchStatus> incoming = new();
    private readonly ConcurrentDictionary<string,BatchItem[]> manifests = new();
    private readonly ConcurrentDictionary<string,BatchScan> sources = new();
    private readonly ConcurrentDictionary<string,BatchResult[]> details = new();
    private readonly ConcurrentDictionary<string,BatchFolder> folders = new();
    private readonly ConcurrentDictionary<string,CancellationTokenSource> active = new();
    private readonly ConcurrentDictionary<string,bool> capabilities = new();
    internal BatchTransfers Server { get; } = new();
    internal event Action? Changed;
    private CancellationToken lifetime;
    internal string LocalId => identity.Hello.DeviceId;
    internal BatchStatus[] Rows => Server.Snapshot().Concat(incoming.Values).DistinctBy(x=>x.Task.Id).OrderByDescending(x=>x.ExpiresAt).ToArray();
    internal LanBatchManager(DeviceIdentity identity, HistoryRepository repository)
    {
        this.identity=identity; this.repository=repository;
        Server.Changed+=()=>Changed?.Invoke(); Server.Contact+=id=>capabilities[id]=true;
    }
    internal string Capability(TrustedPeer peer) => capabilities.TryGetValue(peer.Hello.DeviceId,out var supported) ? supported ? "支持批量传输" : "需要升级 Clip" : "等待设备连接";
    internal bool Supported(TrustedPeer peer) => capabilities.GetValueOrDefault(peer.Hello.DeviceId);
    internal void Offer(BatchScan scan, TrustedPeer peer, string? retryOf=null)
    {
        if (!Supported(peer)) throw new IOException(Capability(peer));
        if (scan.Errors.Length>0) throw new IOException(string.Join("\n",scan.Errors));
        var summary=BatchContract.Summary(Protocol.Id(),scan.Items,retryOf);
        Server.Offer(LocalId,peer.Hello.DeviceId,summary,scan.Items,scan.Open);
        sources[summary.Id]=scan; manifests[summary.Id]=scan.Items; Changed?.Invoke();
    }
    internal BatchResult[] Details(string id) => details.GetValueOrDefault(id) ?? Server.Results(id);
    internal BatchItem[] Items(string id) => manifests.GetValueOrDefault(id) ?? Server.Items(id);
    internal async Task Load(BatchStatus row)
    {
        if (Server.Snapshot().Any(x=>x.Task.Id==row.Task.Id)) { manifests[row.Task.Id]=Server.Items(row.Task.Id); details[row.Task.Id]=Server.Results(row.Task.Id); return; }
        var peer=repository.Peers().Single(p=>p.Hello.DeviceId==row.Sender);
        using var client=new BatchConnection(identity,peer);
        manifests[row.Task.Id]=await client.Manifest(row,lifetime); details[row.Task.Id]=await client.Details(row,lifetime);
    }
    internal async Task Run(CancellationToken token)
    {
        lifetime=token;
        try
        {
            while(!token.IsCancellationRequested)
            {
                var peers=repository.Peers(); Server.RevokeExcept(peers.Select(p=>p.Hello.DeviceId).ToHashSet(),LocalId);
                foreach(var row in incoming.Values.Where(r=>!peers.Any(p=>p.Hello.DeviceId==r.Sender)))
                { if(active.TryGetValue(row.Task.Id,out var stop)) stop.Cancel(); incoming[row.Task.Id]=row with{State="cancelled"}; }
                await Task.WhenAll(peers.Where(p=>p.Address is not null&&p.Hello.ListenPort!=0).Select(p=>Poll(p,token)));
                Server.Sweep(); Changed?.Invoke(); await Task.Delay(1000,token);
            }
        }
        catch(OperationCanceledException) when(token.IsCancellationRequested) { }
        finally { foreach(var stop in active.Values) stop.Cancel(); }
    }
    private async Task Poll(TrustedPeer peer,CancellationToken token)
    {
        try
        {
            using var client=new BatchConnection(identity,peer);
            await client.Call<System.Text.Json.JsonElement>("capabilities",new{},token); capabilities[peer.Hello.DeviceId]=true;
            var rows=await client.Call<BatchStatus[]>("list",new BatchList(),token);
            foreach(var row in rows.Where(x=>x.Recipient==LocalId))
            {
                var id=row.Task.Id;
                if(active.TryGetValue(id,out var operation))
                { if(row.State is "cancelled" or "failed" or "expired") operation.Cancel(); continue; }
                incoming[id]=row;
            }
        }
        catch(HttpRequestException e) when(e.StatusCode==HttpStatusCode.NotFound) { capabilities[peer.Hello.DeviceId]=false; }
        catch(Exception) when(!token.IsCancellationRequested) { capabilities.TryRemove(peer.Hello.DeviceId,out _); }
    }
    internal async Task Decide(BatchStatus row,string action,string? directory=null)
    {
        var id=row.Task.Id;
        if(action=="cancel"&&active.TryGetValue(id,out var operation)) operation.Cancel();
        if(!incoming.ContainsKey(id))
        {
            if(action!="accept") { Server.Decision(id,action); return; }
            await Load(row);
            var folder=new BatchFolder(directory!,Items(id)); folders[id]=folder;
            Server.Accept(id,folder.Prepare);
            foreach(var item in Items(id).Where(x=>x.Kind=="directory").OrderBy(x=>x.Path.Count(c=>c=='/')))
            {
                try { var path=folder.CreateDirectory(item); Server.LocalResult(id,new(item.Id,"saved",SavedPath:path)); }
                catch(Exception) { Server.LocalResult(id,new(item.Id,"failed",Error:"无法创建目录，请检查权限与空间。")); }
            }
            Changed?.Invoke(); return;
        }
        var peer=repository.Peers().Single(p=>p.Hello.DeviceId==row.Sender);
        using var client=new BatchConnection(identity,peer);
        var key=new BatchRequest(id,row.Task.Digest);
        if(action!="accept") { incoming[id]=await client.Call<BatchStatus>(action,key,lifetime); Changed?.Invoke(); return; }
        await Load(row);
        var target=new BatchFolder(directory!,Items(id)); folders[id]=target;
        using var stop=CancellationTokenSource.CreateLinkedTokenSource(lifetime);
        if(!active.TryAdd(id,stop)) return;
        try
        {
            incoming[id]=await client.Call<BatchStatus>("accept",key,stop.Token);
            foreach(var item in Items(id).OrderBy(x=>x.Path.Count(c=>c=='/')))
            {
                stop.Token.ThrowIfCancellationRequested();
                var entry=key with{Entry=item.Id};
                try
                {
                    long bytes=0; string? hash=null; var path=target.Mapping[item.Path];
                    if(item.Kind=="directory") target.CreateDirectory(item);
                    else
                    {
                        using var file=target.Prepare(item);
                        var result=await client.Download(entry,item.Size,file.Stream,bytes=>Progress(id,item.Id,bytes),stop.Token);
                        bytes=result.Bytes; hash=result.Hash;
                        var remote=(await client.Details(row,stop.Token)).Single(x=>x.Id==item.Id);
                        for(var retry=0;remote.State=="transferring"&&retry<20;retry++)
                        { await Task.Delay(100,stop.Token); remote=(await client.Details(row,stop.Token)).Single(x=>x.Id==item.Id); }
                        Protocol.Require(remote.Hash==hash&&remote.Bytes==bytes);
                        stop.Token.ThrowIfCancellationRequested(); file.Commit();
                    }
                    UpdateResult(id,new(item.Id,"saved",bytes,SavedPath:path,Hash:hash));
                    await client.Call<BatchStatus>("saved",entry with{Bytes=bytes,Hash=hash},stop.Token);
                }
                catch(Exception) when(!stop.IsCancellationRequested)
                {
                    UpdateResult(id,new(item.Id,"failed",Error:"来源改变、连接中断或保存失败。"));
                    await client.Call<BatchStatus>("entry-fail",entry with{Error="来源改变、连接中断或保存失败。"},stop.Token);
                }
            }
            incoming[id]=await client.Call<BatchStatus>("finish",key,stop.Token);
        }
        catch(OperationCanceledException) { incoming[id]=row with{State="cancelled"}; }
        finally { active.TryRemove(id,out _); Changed?.Invoke(); }
    }
    private void UpdateResult(string id,BatchResult result)
    {
        details.AddOrUpdate(id,[result],(_,rows)=>rows.Where(x=>x.Id!=result.Id).Append(result).ToArray()); Changed?.Invoke();
    }
    private void Progress(string id,string entry,long bytes) => details.AddOrUpdate(id,[new(entry,"transferring",bytes)],(_,rows)=>rows.Where(x=>x.Id!=entry).Append(new(entry,"transferring",bytes)).ToArray());
}
