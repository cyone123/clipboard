using Clip.Lan;

namespace Clip.Lan;

public sealed class BatchConnection(DeviceIdentity identity, TrustedPeer peer) : IDisposable
{
    private readonly LanHttpsClient transport = new(new Uri(peer.Address ?? throw new IOException("等待设备连接。")),peer.Hello.PublicKey);
    private async Task<SignedRequest> Proof(string action, object body, CancellationToken token)
    {
        var nonce = Protocol.Decode<string>(await transport.Call("challenge",Protocol.Encode(identity.Hello.DeviceId),token));
        var json = Protocol.Encode(body);
        return new(identity.Hello.DeviceId,nonce,json,identity.Sign(Protocol.RequestProof(peer.Hello.DeviceId,"file-v2-"+action,nonce,json)));
    }
    public async Task<T> Call<T>(string action, object body, CancellationToken token = default) =>
        Protocol.Decode<T>(await transport.Post("file-transfer/v2/"+action,Protocol.Encode(await Proof(action,body,token)),token));
    public async Task<BatchItem[]> Manifest(BatchStatus status, CancellationToken token)
    {
        var pages = new List<BatchPage>();
        for (var i=0;i<(status.Task.Count+127)/128;i++) pages.Add(await Call<BatchPage>("manifest",new BatchRequest(status.Task.Id,status.Task.Digest,Index:i),token));
        return BatchContract.Assemble(status.Task,pages.ToArray());
    }
    public async Task<BatchResult[]> Details(BatchStatus status, CancellationToken token)
    {
        var results = new List<BatchResult>();
        for (var i=0;i<(status.Task.Count+127)/128;i++) results.AddRange((await Call<BatchDetails>("details",new BatchRequest(status.Task.Id,status.Task.Digest,Index:i),token)).Results);
        return results.ToArray();
    }
    public async Task<BatchResult> Result(BatchStatus status, BatchItem[] items, string entry, CancellationToken token)
    {
        var index=Array.FindIndex(items,item=>item.Id==entry); Protocol.Require(index>=0);
        var page=await Call<BatchDetails>("details",new BatchRequest(status.Task.Id,status.Task.Digest,Index:index/128),token);
        return page.Results.Single(result=>result.Id==entry);
    }
    public async Task<(long Bytes,string Hash)> Download(BatchRequest key, long? size, Stream target, Action<long> progress, CancellationToken token) =>
        await transport.DownloadBatch(await Proof("download",key,token),size,target,progress,token);
    public void Dispose() => transport.Dispose();
}
