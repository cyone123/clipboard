using System.Security.Cryptography;
using System.Text;

namespace Clip.Lan;

/// <summary>One pairing exchange. The TLS endpoint's presented key is bound into Context before committing.</summary>
public sealed class PairingExchange
{
    public string Context { get; }
    public string Nonce { get; }
    public string Commitment => Commit(Context, Nonce);
    private string? remoteCommitment;
    private string? remoteNonce;
    private readonly long deadline;
    private readonly Func<long> clock;
    private bool closed;
    public bool LocalConfirmed { get; private set; }
    public bool RemoteConfirmed { get; private set; }
    public PairingExchange(string sessionId, PeerHello server, PeerHello client, Func<long>? clock = null, string? nonce = null)
    {
        server.Validate(); client.Validate(); Protocol.Require(Protocol.ValidId(sessionId) && server.DeviceId != client.DeviceId);
        this.clock = clock ?? (() => Environment.TickCount64); deadline = this.clock() + 120000;
        Context = Convert.ToBase64String(Protocol.Fields("clip-pair-v1", sessionId, server.DeviceId, server.PublicKey, client.DeviceId, client.PublicKey));
        Nonce = nonce ?? Convert.ToHexString(RandomNumberGenerator.GetBytes(32)).ToLowerInvariant();
        Protocol.Require(Protocol.ValidHash(Nonce));
    }
    public static string Commit(string context, string nonce) => Protocol.Hash(Protocol.Fields("clip-commit-v1", context, nonce));
    private void Check() { if (closed || clock() >= deadline) { closed = true; throw new InvalidOperationException("Pairing expired"); } }
    public void ReceiveCommitment(string commitment) { Check(); Protocol.Require(remoteCommitment is null && Protocol.ValidHash(commitment)); remoteCommitment = commitment; }
    public string Reveal() { Check(); Protocol.Require(remoteCommitment is not null); return Nonce; }
    public void ReceiveReveal(string nonce)
    {
        Check(); Protocol.Require(remoteNonce is null && Protocol.ValidHash(nonce) && remoteCommitment == Commit(Context, nonce)); remoteNonce = nonce;
    }
    public string Code(bool server)
    {
        Check(); Protocol.Require(remoteNonce is not null);
        var bytes = SHA256.HashData(Protocol.Fields("clip-sas-v1", Context, server ? Nonce : remoteNonce!, server ? remoteNonce! : Nonce));
        var number = System.Buffers.Binary.BinaryPrimitives.ReadUInt32BigEndian(bytes.AsSpan(0, 4)) % 1000000;
        return number.ToString("D6", System.Globalization.CultureInfo.InvariantCulture);
    }
    public void ConfirmLocal(string displayedCode, bool server) { Check(); Protocol.Require(displayedCode == Code(server)); LocalConfirmed = true; }
    public void ConfirmRemote() { Check(); Protocol.Require(remoteNonce is not null); RemoteConfirmed = true; }
    public bool Complete { get { Check(); return LocalConfirmed && RemoteConfirmed; } }
    public void Cancel() => closed = true;
}

public sealed class ReplayWindow
{
    private readonly Dictionary<string, long> used = new(StringComparer.Ordinal);
    private readonly object gate = new();
    public bool Accept(string nonce, long now)
    {
        if (!Protocol.ValidHash(nonce)) return false;
        lock (gate)
        {
            foreach (var key in used.Where(p => p.Value <= now).Select(p => p.Key).ToArray()) used.Remove(key);
            if (used.Count >= 4096 || used.ContainsKey(nonce)) return false;
            used[nonce] = now + 120000; return true;
        }
    }
}
