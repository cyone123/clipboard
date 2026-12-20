namespace Clip.Lan;

/// <summary>Cloud batches are transport journals; original event identities remain unchanged.</summary>
public sealed class WebDavEngine(IDavStore store, WebDavTransport transport, string profile, string writer)
{
    public Action<string>? Progress { get; set; }
    public int Missing { get; private set; }
    public long ImageLimit { get; set; }=25L*1024*1024;
    public string DownloadDirectory { get; set; }=Path.Combine(Path.GetTempPath(),"ClipDav",profile,writer);
    public Func<Change,string,CancellationToken,Task>? InstallImage { get; set; }
    private readonly HashSet<string> unavailable=[];
    private bool Unavailable(Change asset) { if(store.DavRetained(asset.ContentId))unavailable.Add(asset.PayloadHash!);return false; }
    private string? Get(string key)=>store.DavGet(profile,key);
    private void Set(params (string Key,string Value)[] pairs)=>store.DavWrite(profile,pairs.ToDictionary(p=>p.Key,p=>p.Value));
    private static string Blob(string hash)=>$"blobs/{hash[..2]}/{hash}";
    private async Task<string> Library(CancellationToken token)
    {
        var bytes=await transport.Request("GET","metadata/protocol.json",token:token);
        var known=Get("repository");
        if(bytes is null)
        {
            Protocol.Require(known is null); await transport.InitializeRoot(token);
            var candidate=new DavLibrary(1,Protocol.Id());
            try { await transport.Publish("metadata/protocol.json",Protocol.Utf8(Protocol.Encode(candidate)),false,token); }
            catch(InvalidDataException) { } // A concurrent first device may have initialized the same empty directory.
            bytes=await transport.Request("GET","metadata/protocol.json",token:token);
        }
        var library=Protocol.Decode<DavLibrary>(System.Text.Encoding.UTF8.GetString(bytes ?? throw new InvalidDataException("Missing cloud library")));
        Protocol.Require(library.ProtocolVersion==1 && Protocol.ValidId(library.RepositoryId) && (known is null || known==library.RepositoryId));
        Set(("repository",library.RepositoryId)); return library.RepositoryId;
    }
    private async Task<DavHead> Head(string id,string repo,CancellationToken token)
    {
        var bytes=await transport.Request("GET",$"streams/{id}/head.json",token:token);
        if(bytes is null) return new(1,repo,id,0);
        var head=Protocol.Decode<DavHead>(System.Text.Encoding.UTF8.GetString(bytes));
        Protocol.Require(head.ProtocolVersion==1 && head.RepositoryId==repo && head.WriterId==id && head.Seq is >=0 and <=9007199254740991); return head;
    }
    public async Task Run(CancellationToken token=default)
    {
        Protocol.Require(Protocol.ValidId(writer)); Missing=0; unavailable.Clear(); Progress?.Invoke("正在核对同步库");
        var repo=await Library(token); await transport.Ensure("streams",token);
        var writers=await transport.Writers(token); Protocol.Require(writers.Length<256 || writers.Contains(writer));
        var brokenStreams=0;
        foreach(var id in writers.Where(id=>id!=writer))
        {
            try {
            var head=await Head(id,repo,token); var read=long.Parse(Get("read:"+id)??"0"); Protocol.Require(head.Seq>=read);
            while(read<head.Seq)
            {
                token.ThrowIfCancellationRequested(); var seq=read+1; Progress?.Invoke($"正在接收历史 · 批次 {seq}/{head.Seq}");
                var bytes=await transport.Request("GET",$"streams/{id}/batches/{(seq-1)/256}/{seq}.json",token:token) ?? throw new InvalidDataException("Missing committed batch");
                var batch=Protocol.Decode<DavBatch>(System.Text.Encoding.UTF8.GetString(bytes)); batch.Validate();
                Protocol.Require(batch.RepositoryId==repo && batch.WriterId==id && batch.Seq==seq);
                token.ThrowIfCancellationRequested(); store.DavReceive(profile,batch); read=seq;
            }
            } catch(Exception e) when(e is InvalidDataException or System.Text.Json.JsonException) { brokenStreams++; }
        }
        var local=await Head(writer,repo,token); var published=long.Parse(Get("published")??"0");
        while(true)
        {
            token.ThrowIfCancellationRequested(); DavBatch batch; long end;
            var frozen=Get("pending");
            if(!string.IsNullOrEmpty(frozen)) { batch=Protocol.Decode<DavBatch>(frozen); end=long.Parse(Get("pending-end")!); }
            else
            {
                Protocol.Require(local.Seq==published);
                var entries=store.DavEvents(long.Parse(Get("position")??"0")); if(entries.Count==0) break;
                var records=new List<DavRecord>();
                foreach(var entry in entries) { token.ThrowIfCancellationRequested(); records.Add(new(entry.Event,await UploadBody(entry.Event,token))); }
                batch=new(1,repo,writer,published+1,records); batch.Validate(); end=entries[^1].Position;
                Set(("pending",Protocol.Encode(batch)),("pending-end",Protocol.Number(end)));
            }
            batch.Validate(); Protocol.Require(batch.RepositoryId==repo && batch.WriterId==writer && batch.Seq==published+1 && local.Seq>=published && local.Seq<=batch.Seq);
            Progress?.Invoke($"正在发布历史 · 批次 {batch.Seq}");
            await transport.Publish(batch.Path,Protocol.Utf8(string.IsNullOrEmpty(frozen)?Protocol.Encode(batch):frozen),false,token);
            var next=new DavHead(1,repo,writer,batch.Seq);
            await transport.Publish($"streams/{writer}/head.json",Protocol.Utf8(Protocol.Encode(next)),true,token,Protocol.Utf8(Protocol.Encode(local)));
            local=next;
            token.ThrowIfCancellationRequested(); published=batch.Seq;
            Set(("position",Protocol.Number(end)),("published",Protocol.Number(published)),("pending",""),("pending-end",""));
        }
        long repair=0;
        while(true) { var entries=store.DavEvents(repair); if(entries.Count==0) break;
            foreach(var entry in entries) if(entry.Event.Kind=="upsert" && Get("ack:"+entry.Event.PayloadHash)!="true") await UploadBody(entry.Event,token);
            repair=entries[^1].Position; }
        var failed=new HashSet<string>();
        while(true)
        {
            var pending=store.DavMissing().Where(a=>!failed.Contains(a.PayloadHash!)).ToArray(); if(pending.Length==0) break;
            foreach(var asset in pending) {
                try {
                    if(asset.ContentId.StartsWith("text:")) {
                        var text=await transport.Request("GET",Blob(asset.PayloadHash!),limit:Protocol.TextLimit,token:token);
                        if(text is null) { failed.Add(asset.PayloadHash!); continue; }
                        Protocol.Require(text.LongLength==asset.ByteSize && Protocol.Hash(text)==asset.PayloadHash);
                        token.ThrowIfCancellationRequested(); store.StoreText(asset.PayloadHash!,text); continue;
                    }
                    if(asset.ContentId.StartsWith("image:")) Protocol.Require(asset.ByteSize<=ImageLimit && InstallImage is not null);
                    var ready=await DavDownload.Run(transport,asset,DownloadDirectory,async path=> {
                        token.ThrowIfCancellationRequested();
                        if(asset.ContentId.StartsWith("text:")) store.StoreText(asset.PayloadHash!,await File.ReadAllBytesAsync(path,token));
                        else await InstallImage!(asset,path,token);
                    },token);
                    if(!ready) failed.Add(asset.PayloadHash!);
                } catch(Exception e) when(e is InvalidDataException or IOException or ArgumentException or System.Runtime.InteropServices.COMException && e is not DavException) { failed.Add(asset.PayloadHash!); }
            }
        }
        Missing=failed.Union(unavailable).Count();
        Protocol.Require(brokenStreams==0);
        Set(("last-success",DateTimeOffset.UtcNow.ToUnixTimeMilliseconds().ToString()));
    }
    private async Task<bool> UploadBody(Change asset,CancellationToken token)
    {
        if(asset.Kind!="upsert") return false;
        if(Get("ack:"+asset.PayloadHash)=="true") return true;
        if(asset.ContentId.StartsWith("image:") && asset.ByteSize>ImageLimit) return Unavailable(asset);
        var bytes=store.ReadPayload(asset.PayloadHash!,0,Protocol.ChunkSize); if(bytes is null) return Unavailable(asset);
        using var output=new MemoryStream(); output.Write(bytes);
        while(output.Length<asset.ByteSize) { bytes=store.ReadPayload(asset.PayloadHash!,output.Length,(int)Math.Min(Protocol.ChunkSize,asset.ByteSize-output.Length)); if(bytes is null || bytes.Length==0) return Unavailable(asset); output.Write(bytes); }
        var payload=output.ToArray(); if(payload.Length!=asset.ByteSize || Protocol.Hash(payload)!=asset.PayloadHash) return Unavailable(asset);
        try { await transport.Publish(Blob(asset.PayloadHash!),payload,false,token); }
        catch(DavException e) when(e.Status is 413 or 415) { return Unavailable(asset); }
        Set(("ack:"+asset.PayloadHash,"true")); unavailable.Remove(asset.PayloadHash!); return true;
    }
}
