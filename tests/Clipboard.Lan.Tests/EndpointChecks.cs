using Clip.Lan;
using Microsoft.Data.Sqlite;
using System.Security.Cryptography;

internal sealed class TestReplica : ISyncReplica, IDavStore, IDisposable
{
    private readonly SqliteConnection db = new("Data Source=:memory:");
    private readonly object gate = new();
    public TestReplica(string id) { db.Open(); SyncRepository.Initialize(db); SyncRepository.Meta(db, null, "device", id); SyncRepository.Meta(db, null, "enabled", "true"); }
    public void Copy(string text) { lock (gate) { using var tx = db.BeginTransaction(); var data = Protocol.Utf8(text); SyncRepository.LocalCapture(db, tx, "text:" + Protocol.Hash(data), data, 1); tx.Commit(); } }
    public Dictionary<string, long> Cursors() { lock (gate) return SyncRepository.Cursors(db); }
    public List<Change> Changes(Dictionary<string, long> cursors) { lock (gate) return SyncRepository.Changes(db, cursors); }
    public void Receive(IReadOnlyList<Change> changes) { lock (gate) { using var tx = db.BeginTransaction(); foreach (var e in changes) SyncRepository.Apply(db, tx, e); tx.Commit(); } }
    public byte[]? ReadPayload(string hash, long offset, int count) { lock (gate) return SyncRepository.Payload(db, hash)?.Skip((int)offset).Take(count).ToArray(); }
    public void StoreText(string hash, byte[] data) { lock (gate) { using var tx = db.BeginTransaction(); SyncRepository.PutPayload(db, tx, hash, data); tx.Commit(); } }
    public List<Change> MissingPayloads() { lock(gate) { using var query=SyncRepository.Command(db,null,"SELECT DISTINCT content FROM lan_lives WHERE deleted=0 AND upsert_json IS NOT NULL"); var contents=new List<string>(); using(var reader=query.ExecuteReader())while(reader.Read())contents.Add(reader.GetString(0)); return contents.Select(c=>SyncRepository.Project(db,null,c)!.Asset).Where(a=>ReadPayload(a.PayloadHash!,0,1) is null).ToList(); } }
    private readonly List<TrustedPeer> peers = [];
    public List<TrustedPeer> Peers() { lock (gate) return peers.ToList(); }
    public void SavePeer(TrustedPeer peer) { lock (gate) { peers.RemoveAll(p => p.Hello.DeviceId == peer.Hello.DeviceId); peers.Add(peer); } }
    public void RemovePeer(string id) { lock (gate) peers.RemoveAll(p => p.Hello.DeviceId == id); }
    public void Acknowledge(string id, Dictionary<string, long> cursors) { }
    public void AcknowledgePayload(string id, string hash) { }
    public string? DavGet(string profile,string key) { lock(gate) return DavSql.Get(db,null,profile,key); }
    public void DavWrite(string profile,Dictionary<string,string> values) { lock(gate) { using var tx=db.BeginTransaction(); foreach(var (k,v) in values) DavSql.Set(db,tx,profile,k,v); tx.Commit(); } }
    public List<DavEntry> DavEvents(long after) { lock(gate) return DavSql.Events(db,after); }
    public void DavReceive(string profile,DavBatch batch) { lock(gate) { using var tx=db.BeginTransaction(); foreach(var record in batch.Records) SyncRepository.Apply(db,tx,record.Event); DavSql.Set(db,tx,profile,"read:"+batch.WriterId,batch.Seq.ToString()); tx.Commit(); } }
    public void Property(string content,bool? favorite) { lock(gate) { using var tx=db.BeginTransaction(); SyncRepository.LocalProperty(db,tx,content,favorite); tx.Commit(); } }
    public void Dispose() => db.Dispose();
}

internal static class EndpointChecks
{
    public static async Task Run(Action<bool, string> check)
    {
        using var serverId = new DeviceIdentity(Protocol.Id(), "server", ECDsa.Create(ECCurve.NamedCurves.nistP256));
        using var clientId = new DeviceIdentity(Protocol.Id(), "client", ECDsa.Create(ECCurve.NamedCurves.nistP256));
        using var serverStore = new TestReplica(serverId.Hello.DeviceId); using var clientStore = new TestReplica(clientId.Hello.DeviceId);
        var endpoint = new SyncEndpoint(serverId, serverStore);
        await using var host = await LanHttpsHost.Start(serverId, endpoint.Dispatch, 0, true);
        using var raw = new LanHttpsClient(host.Address, serverId.Hello.PublicKey);
        var denied = false; try { await raw.Call("challenge", Protocol.Encode(clientId.Hello.DeviceId)); } catch (HttpRequestException) { denied = true; }
        check(denied, "unpaired TLS client cannot get authenticated challenge");
        check(!endpoint.RecentlyConnected(clientId.Hello.DeviceId), "unauthenticated traffic cannot mark peer connected");
        endpoint.OpenPairing(); using var pair = new PairingClient(clientId, host.Address.ToString()); await pair.Start(default);
        check(pair.Code == endpoint.PairCode, "real TLS pairing commit/reveal agrees on SAS");
        check(endpoint.HasPendingPair && !endpoint.PairConfirmedLocally, "actual TLS request exposes pairing card only while pending");
        check(!await pair.Confirm(default) && serverStore.Peers().Count == 0, "remote confirmation alone cannot expose history");
        endpoint.ConfirmPairing(endpoint.PairCode!); check(await pair.Status(default) && serverStore.Peers().Count == 1, "both explicit confirmations grant peer trust");
        check(!endpoint.HasPendingPair && endpoint.PairingSecondsRemaining == 0, "completed pairing hides card and countdown");
        using (var nextId = new DeviceIdentity(Protocol.Id(), "next client", ECDsa.Create(ECCurve.NamedCurves.nistP256)))
        {
            endpoint.OpenPairing(); using var next = new PairingClient(nextId, host.Address.ToString()); await next.Start(default);
            endpoint.ConfirmPairing(endpoint.PairCode!);
            check(endpoint.HasPendingPair && endpoint.PairConfirmedLocally, "local confirmation keeps pairing card in disabled waiting state");
            check(await next.Confirm(default) && !endpoint.HasPendingPair, "second confirmation dismisses locally waiting pairing card");
        }
        var peer = new TrustedPeer(serverId.Hello, host.Address.ToString()); clientStore.SavePeer(peer);
        serverStore.Copy("from server"); clientStore.Copy("from client");
        using var connection = new SyncConnection(clientId, peer);
        await connection.Exchange(clientStore, [], false, default);
        check(endpoint.RecentlyConnected(clientId.Hello.DeviceId), "authenticated phone-style inbound sync marks peer connected");
        endpoint.ForgetConnections(); check(!endpoint.RecentlyConnected(clientId.Hello.DeviceId), "LAN stop can clear stale connected state");
        check(clientStore.Changes([]).Count == 2 && serverStore.Changes([]).Count == 2, "real HTTPS exchanges both directions without new origin events");
        var serverAsset = serverStore.Changes([]).Single(c => c.OriginDeviceId == serverId.Hello.DeviceId);
        check(System.Text.Encoding.UTF8.GetString((await connection.ReadRange(serverAsset.PayloadHash!, 0, 262144, default))!) == "from server", "authenticated HTTP Range returns exact original bytes");
        var clientAsset = clientStore.Changes([]).Single(c => c.OriginDeviceId == clientId.Hello.DeviceId);
        check(System.Text.Encoding.UTF8.GetString(serverStore.ReadPayload(clientAsset.PayloadHash!, 0, 262144)!) == "from client", "client uploads missing content to server without Android listener");
        using var relayStore = new TestReplica(Protocol.Id()); relayStore.Receive(clientStore.Changes([])); serverStore.Receive(relayStore.Changes([]));
        check(serverStore.Changes([]).Count == 2, "relay cycle retains op identity and converges");
        var nonce = Protocol.Decode<string>(await raw.Call("challenge", Protocol.Encode(clientId.Hello.DeviceId)));
        var body = Protocol.Encode(new ExchangeRequest([], [], false));
        var request = Protocol.Encode(new SignedRequest(clientId.Hello.DeviceId, nonce, body, clientId.Sign(Protocol.RequestProof(serverId.Hello.DeviceId, "exchange", nonce, body))));
        await raw.Call("exchange", request);
        denied = false; try { await raw.Call("exchange", request); } catch (HttpRequestException) { denied = true; }
        check(denied, "server-issued challenge is one-use across replay");
        serverStore.RemovePeer(clientId.Hello.DeviceId);
        denied = false; try { await connection.Exchange(clientStore, [], false, default); } catch (HttpRequestException) { denied = true; }
        check(denied, "revocation immediately rejects subsequent requests");
    }
}
