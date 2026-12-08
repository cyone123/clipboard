namespace Clip.Lan;

public sealed class FileTransferConnection(DeviceIdentity identity, TrustedPeer peer) : IDisposable
{
    private readonly LanHttpsClient transport = new(new Uri(peer.Address ?? throw new InvalidOperationException("Missing endpoint")), peer.Hello.PublicKey);

    private async Task<SignedRequest> Proof(string action, string body, CancellationToken token)
    {
        var nonce = Protocol.Decode<string>(await transport.Call("challenge", Protocol.Encode(identity.Hello.DeviceId), token));
        return new(identity.Hello.DeviceId, nonce, body, identity.Sign(Protocol.RequestProof(peer.Hello.DeviceId, "file-v1-" + action, nonce, body)));
    }

    public async Task<T> Call<T>(string action, object body, CancellationToken token)
    {
        var proof = await Proof(action, Protocol.Encode(body), token);
        return Protocol.Decode<T>(await transport.Post("file-transfer/v1/" + action, Protocol.Encode(proof), token));
    }

    public async Task Download(FileInvite file, Stream output, Action<long> progress, CancellationToken token)
    {
        var proof = await Proof("download", Protocol.Encode(file), token);
        await transport.DownloadFile(proof, file, output, progress, token);
    }

    public void Dispose() => transport.Dispose();
}
