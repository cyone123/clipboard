using System.Collections.Concurrent;
using System.Security.Cryptography;

namespace Clip.Lan;

public sealed record SignedRequest(string DeviceId, string Nonce, string Body, string Signature);
public sealed record PairStart(string SessionId, PeerHello Server);
public sealed record PairValue(string SessionId, string Value);
public sealed record PairCommitResult(string Commitment);
public sealed record PairRevealResult(string Nonce);
public sealed record PairStatus(bool Complete);
public sealed record ExchangeRequest(Dictionary<string, long> Cursors, List<Change> Changes, bool Wait = false);
public sealed record ExchangeResult(Dictionary<string, long> Cursors, List<Change> Changes, List<Change> Missing);
public sealed record PayloadRequest(string Hash, long Offset, int Count);
public sealed record PayloadResult(string? Data);
public sealed record UploadRequest(string Hash, long Offset, long Total, string? Data = null);
public sealed record UploadResult(long Offset, bool Complete = false, string? Error = null);

public sealed class SyncEndpoint(DeviceIdentity identity, ISyncReplica store, string? stagingDirectory = null, Func<Change, string, CancellationToken, Task>? install = null, Func<long>? time = null)
{
    private readonly Func<long> pairingClock = time ?? (() => Environment.TickCount64);
    private readonly ConcurrentDictionary<string, long> contacts = new();
    public void ForgetConnections() => contacts.Clear();
    public bool RecentlyConnected(string id) => contacts.TryGetValue(id, out var at) && Environment.TickCount64 - at < 45000;
    public bool HasContentFailures => !rejectedPayloads.IsEmpty;
    public RealtimeMailbox Realtime { get; } = new();
    private readonly ConcurrentDictionary<string, byte> rejectedPayloads = new();
    public void RetryContent() => rejectedPayloads.Clear();
    private readonly BlobTransfer staging = new(stagingDirectory ?? Path.Combine(Path.GetTempPath(), "ClipLan", identity.Hello.DeviceId));
    private readonly object gate = new();
    private long pairingDeadline;
    private int failed;
    private PairSession? pair;
    private readonly Dictionary<string, (string Device, long Deadline)> challenges = [];
    private sealed record PairSession(string Id, PeerHello Client, PairingExchange Exchange, string? ReverseAddress);
    public string? PairCode { get { lock (gate) { try { return pair?.Exchange.Code(true); } catch (Exception e) when (e is InvalidDataException or InvalidOperationException) { return null; } } } }
    public string? PairName { get { lock (gate) return pair?.Client.Name; } }
    public int PairingSecondsRemaining
    {
        get { lock (gate) {
            if (failed >= 5 || pairingClock() >= pairingDeadline) return 0;
            try { if (pair?.Exchange.Complete == true) return 0; } catch (InvalidOperationException) { return 0; }
            return (int)Math.Clamp((pairingDeadline - pairingClock() + 999) / 1000, 0, 120);
        } }
    }
    public bool HasPendingPair { get { lock (gate) return pair is not null && PairingSecondsRemaining > 0; } }
    public bool PairConfirmedLocally { get { lock (gate) return HasPendingPair && pair!.Exchange.LocalConfirmed; } }
    public event Action? Changed;
    public void OpenPairing() { lock (gate) { pair?.Exchange.Cancel(); pair = null; failed = 0; pairingDeadline = pairingClock() + 120000; } Changed?.Invoke(); }
    public void CancelPairing() { lock (gate) { pairingDeadline = 0; pair?.Exchange.Cancel(); pair = null; } Changed?.Invoke(); }
    public void ConfirmPairing(string displayedCode)
    {
        lock (gate) { RequireWindow(); var current = pair ?? throw new InvalidOperationException(); current.Exchange.ConfirmLocal(displayedCode, true); SaveIfComplete(current); }
        Changed?.Invoke();
    }
    private void RequireWindow() { if (pairingClock() >= pairingDeadline || failed >= 5) throw new UnauthorizedAccessException(); }
    private void SaveIfComplete(PairSession current)
    {
        if (current.Exchange.Complete) { store.SavePeer(new(current.Client, current.ReverseAddress)); Changed?.Invoke(); }
    }
    public async Task<string> Dispatch(string action, string body, CancellationToken token)
    {
        if (action == "hello") return Protocol.Encode(identity.Hello);
        if (action == "pair-start")
        {
            lock (gate)
            {
                RequireWindow(); var client = Protocol.Decode<PeerHello>(body); client.Validate();
                if (pair is not null) { failed++; throw new InvalidOperationException("Pairing already active"); }
                var remote = LanHttpsHost.RemoteAddress.Value;
                var address = client.ListenPort == 0 || remote is null ? null : $"https://{(remote.AddressFamily == System.Net.Sockets.AddressFamily.InterNetworkV6 ? "[" + remote + "]" : remote.ToString())}:{client.ListenPort}/";
                var id = Protocol.Id(); pair = new(id, client, new(id, identity.Hello, client, pairingClock), address);
                Changed?.Invoke(); return Protocol.Encode(new PairStart(id, identity.Hello));
            }
        }
        if (action.StartsWith("pair-"))
        {
            lock (gate)
            {
                RequireWindow();
                try
                {
                    var request = Protocol.Decode<SignedRequest>(body); var current = pair ?? throw new UnauthorizedAccessException();
                    if (request.DeviceId != current.Client.DeviceId || request.Nonce != current.Id || !DeviceIdentity.Verify(current.Client.PublicKey, Protocol.RequestProof(identity.Hello.DeviceId, action, request.Nonce, request.Body), request.Signature)) throw new UnauthorizedAccessException();
                    var value = Protocol.Decode<PairValue>(request.Body); Protocol.Require(value.SessionId == current.Id);
                    string response;
                    switch (action)
                    {
                        case "pair-commit": current.Exchange.ReceiveCommitment(value.Value); response = Protocol.Encode(new PairCommitResult(current.Exchange.Commitment)); break;
                        case "pair-reveal": current.Exchange.ReceiveReveal(value.Value); response = Protocol.Encode(new PairRevealResult(current.Exchange.Reveal())); break;
                        case "pair-confirm": Protocol.Require(value.Value == current.Exchange.Code(true)); current.Exchange.ConfirmRemote(); SaveIfComplete(current); response = Protocol.Encode(new PairStatus(current.Exchange.Complete)); break;
                        case "pair-status": response = Protocol.Encode(new PairStatus(current.Exchange.Complete)); break;
                        default: throw new InvalidDataException();
                    }
                    Changed?.Invoke(); return response;
                }
                catch { failed++; throw; }
            }
        }
        if (action == "challenge")
        {
            var device = Protocol.Decode<string>(body);
            if (!store.Peers().Any(p => p.Hello.DeviceId == device)) throw new UnauthorizedAccessException();
            lock (gate)
            {
                var now = Environment.TickCount64;
                foreach (var key in challenges.Where(p => p.Value.Deadline <= now).Select(p => p.Key).ToArray()) challenges.Remove(key);
                if (challenges.Count >= 4096) throw new UnauthorizedAccessException();
                var nonce = Convert.ToHexString(RandomNumberGenerator.GetBytes(32)).ToLowerInvariant(); challenges[nonce] = (device, now + 120000); return Protocol.Encode(nonce);
            }
        }
        var signed = Protocol.Decode<SignedRequest>(body);
        Authenticate(action, signed);
        contacts[signed.DeviceId] = Environment.TickCount64;
        if (action == "exchange")
        {
            var request = Protocol.Decode<ExchangeRequest>(signed.Body);
            Protocol.Require(request.Cursors.Count <= 256 && request.Cursors.All(p => Protocol.ValidId(p.Key) && p.Value is >= 0 and <= Protocol.IntegerLimit) && request.Changes.Count <= 64);
            store.Receive(request.Changes); store.Acknowledge(signed.DeviceId, request.Cursors); var changes = store.Changes(request.Cursors);
            if (changes.Count == 0 && request.Wait)
            {
                for (var i = 0; i < 2 && changes.Count == 0; i++) { await Task.Delay(1000, token); if (!store.Peers().Any(p => p.Hello.DeviceId == signed.DeviceId)) throw new UnauthorizedAccessException(); changes = store.Changes(request.Cursors); }
            }
            return Protocol.Encode(new ExchangeResult(store.Cursors(), changes, store.MissingPayloads().Where(a => !rejectedPayloads.ContainsKey(a.PayloadHash!)).ToList()));
        }
        if (action == "realtime")
        {
            token.ThrowIfCancellationRequested(); var request = Protocol.Decode<RealtimeRequest>(signed.Body);
            if (!request.Baseline && request.Outbound is not null) Realtime.Receive(request.Outbound);
            return Protocol.Encode(new RealtimeResult(Realtime.LatestId, request.Baseline ? null : Realtime.Export(request.Seen)));
        }
        if (action == "payload")
        {
            var request = Protocol.Decode<PayloadRequest>(signed.Body); var data = store.ReadPayload(request.Hash, request.Offset, request.Count);
            return Protocol.Encode(new PayloadResult(data is null ? null : Convert.ToBase64String(data)));
        }
        if (action == "payload-ack") { store.AcknowledgePayload(signed.DeviceId, Protocol.Decode<string>(signed.Body)); return "{}"; }
        if (action is "upload-offset" or "upload")
        {
            var request = Protocol.Decode<UploadRequest>(signed.Body);
            var asset = store.MissingPayloads().SingleOrDefault(a => a.PayloadHash == request.Hash);
            if (asset is null) return Protocol.Encode(new UploadResult(request.Total, true));
            Protocol.Require(request.Total == asset.ByteSize);
            if (action == "upload-offset") return Protocol.Encode(new UploadResult(staging.Offset(asset)));
            Protocol.Require(request.Data is not null && request.Data.Length <= 349528);
            var bytes = Convert.FromBase64String(request.Data!);
            bool complete;
            try { complete = await staging.Append(asset, request.Offset, bytes, async path =>
            {
                if (install is not null) await install(asset, path, token);
                else { Protocol.Require(asset.ContentId.StartsWith("text:")); store.StoreText(asset.PayloadHash!, await File.ReadAllBytesAsync(path, token)); }
            }, token); }
            catch (OperationCanceledException) { throw; }
            catch (Exception)
            { rejectedPayloads[asset.PayloadHash!] = 0; return Protocol.Encode(new UploadResult(0, false, "content-rejected")); }
            if (complete) store.AcknowledgePayload(signed.DeviceId, asset.PayloadHash!);
            return Protocol.Encode(new UploadResult(complete ? asset.ByteSize : staging.Offset(asset), complete));
        }
        throw new InvalidDataException();
    }

    public TrustedPeer Authenticate(string action, SignedRequest signed)
    {
        var peer = store.Peers().SingleOrDefault(p => p.Hello.DeviceId == signed.DeviceId) ?? throw new UnauthorizedAccessException();
        lock (gate)
        {
            if (!challenges.Remove(signed.Nonce, out var challenge) || challenge.Device != signed.DeviceId || challenge.Deadline <= Environment.TickCount64 ||
                !DeviceIdentity.Verify(peer.Hello.PublicKey, Protocol.RequestProof(identity.Hello.DeviceId, action, signed.Nonce, signed.Body), signed.Signature)) throw new UnauthorizedAccessException();
        }
        return peer;
    }
}

public sealed class SyncConnection(DeviceIdentity identity, TrustedPeer peer) : IDisposable
{
    private readonly LanHttpsClient transport = new(new Uri(peer.Address ?? throw new InvalidOperationException("Missing endpoint")), peer.Hello.PublicKey);
    public async Task<string> Call(string action, string body, CancellationToken token)
    {
        var nonce = Protocol.Decode<string>(await transport.Call("challenge", Protocol.Encode(identity.Hello.DeviceId), token));
        var request = new SignedRequest(identity.Hello.DeviceId, nonce, body, identity.Sign(Protocol.RequestProof(peer.Hello.DeviceId, action, nonce, body)));
        return await transport.Call(action, Protocol.Encode(request), token);
    }
    public async Task<byte[]?> ReadRange(string hash, long offset, int count, CancellationToken token)
    {
        var nonce = Protocol.Decode<string>(await transport.Call("challenge", Protocol.Encode(identity.Hello.DeviceId), token));
        var range = new PayloadRequest(hash, offset, count); var body = Protocol.Encode(range);
        return await transport.Range(range, new SignedRequest(identity.Hello.DeviceId, nonce, body, identity.Sign(Protocol.RequestProof(peer.Hello.DeviceId, "payload", nonce, body))), token);
    }
    public async Task<Dictionary<string, long>> Exchange(ISyncReplica local, Dictionary<string, long> remoteCursors, bool wait, CancellationToken token)
    {
        var outgoing = local.Changes(remoteCursors);
        var response = Protocol.Decode<ExchangeResult>(await Call("exchange", Protocol.Encode(new ExchangeRequest(local.Cursors(), outgoing, wait && outgoing.Count == 0)), token));
        local.Receive(response.Changes); local.Acknowledge(peer.Hello.DeviceId, response.Cursors);
        foreach (var asset in response.Missing)
        {
            asset.Validate();
            if (local.ReadPayload(asset.PayloadHash!, 0, 1) is null) continue;
            var progress = Protocol.Decode<UploadResult>(await Call("upload-offset", Protocol.Encode(new UploadRequest(asset.PayloadHash!, 0, asset.ByteSize)), token));
            while (!progress.Complete && progress.Error is null && progress.Offset < asset.ByteSize)
            {
                var bytes = local.ReadPayload(asset.PayloadHash!, progress.Offset, (int)Math.Min(Protocol.ChunkSize, asset.ByteSize - progress.Offset));
                if (bytes is null) break; Protocol.Require(bytes.Length > 0);
                progress = Protocol.Decode<UploadResult>(await Call("upload", Protocol.Encode(new UploadRequest(asset.PayloadHash!, progress.Offset, asset.ByteSize, Convert.ToBase64String(bytes))), token));
            }
            if (progress.Complete) local.AcknowledgePayload(peer.Hello.DeviceId, asset.PayloadHash!);
        }
        return response.Cursors;
    }
    public void Dispose() => transport.Dispose();
}

public sealed class PairingClient : IDisposable
{
    private readonly DeviceIdentity identity;
    private readonly LanHttpsClient transport;
    public PeerHello? Server { get; private set; }
    private PairingExchange? exchange;
    private string? session;
    public string Address { get; }
    public string Code => exchange?.Code(false) ?? throw new InvalidOperationException();
    public PairingClient(DeviceIdentity identity, string address) { this.identity = identity; Address = address; transport = new(new Uri(address), null, true); }
    public async Task Start(CancellationToken token)
    {
        var response = Protocol.Decode<PairStart>(await transport.Call("pair-start", Protocol.Encode(identity.Hello), token));
        response.Server.Validate(); Protocol.Require(response.Server.PublicKey == transport.CandidateKey);
        session = response.SessionId; Server = response.Server; exchange = new(session, Server, identity.Hello);
        var commit = Protocol.Decode<PairCommitResult>(await Call("pair-commit", exchange.Commitment, token)); exchange.ReceiveCommitment(commit.Commitment);
        var reveal = Protocol.Decode<PairRevealResult>(await Call("pair-reveal", exchange.Reveal(), token)); exchange.ReceiveReveal(reveal.Nonce);
    }
    private Task<string> Call(string action, string value, CancellationToken token)
    {
        var body = Protocol.Encode(new PairValue(session!, value));
        return transport.Call(action, Protocol.Encode(new SignedRequest(identity.Hello.DeviceId, session!, body, identity.Sign(Protocol.RequestProof(Server!.DeviceId, action, session!, body)))), token);
    }
    public async Task<bool> Confirm(CancellationToken token)
    {
        exchange!.ConfirmLocal(Code, false); var response = Protocol.Decode<PairStatus>(await Call("pair-confirm", Code, token));
        if (response.Complete) exchange.ConfirmRemote(); return response.Complete;
    }
    public async Task<bool> Status(CancellationToken token)
    {
        var response = Protocol.Decode<PairStatus>(await Call("pair-status", "", token));
        if (response.Complete) exchange!.ConfirmRemote(); return response.Complete && exchange!.Complete;
    }
    public void Dispose() { exchange?.Cancel(); transport.Dispose(); }
}
