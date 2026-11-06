namespace Clip.Lan;

public interface ISyncStore
{
    Dictionary<string, long> Cursors();
    List<Change> Changes(Dictionary<string, long> cursors);
    void Receive(IReadOnlyList<Change> changes);
    byte[]? ReadPayload(string hash, long offset, int count);
    void StoreText(string hash, byte[] bytes);
    List<Change> MissingPayloads();
}
public interface ISyncReplica : ISyncStore
{
    List<TrustedPeer> Peers();
    void SavePeer(TrustedPeer peer);
    void RemovePeer(string id);
    void Acknowledge(string id, Dictionary<string, long> cursors);
    void AcknowledgePayload(string id, string hash);
}
public sealed record TrustedPeer(PeerHello Hello, string? Address);
