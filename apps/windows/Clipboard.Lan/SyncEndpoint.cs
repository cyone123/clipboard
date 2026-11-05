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
public sealed record ExchangeResult(Dictionary<string, long> Cursors, List<Change> Changes);
public sealed record PayloadRequest(string Hash, long Offset, int Count);
public sealed record PayloadResult(string? Data);

public sealed class SyncEndpoint(DeviceIdentity identity, ISyncReplica store)
{
    private readonly object gate = new();
    private long pairingDeadline;
    private int failed;
    private PairSession? pair;
    private readonly Dictionary<string, (string Device, long Deadline)> challenges = [];
    private sealed record PairSession(string Id, PeerHello Client, PairingExchange Exchange);
    public string? PairCode { get { lock (gate) { try { return pair?.Exchange.Code(true); } catch (Exception e) when (e is InvalidDataException or InvalidOperationException) { return null; } } } }
    public string? PairName { get { lock (gate) return pair?.Client.Name; } }
    public event Action? Changed;
    public void OpenPairing() { lock (gate) { pair?.Exchange.Cancel(); pair = null; failed = 0; pairingDeadline = Environment.TickCount64 + 120000; } Changed?.Invoke(); }
    public void CancelPairing() { lock (gate) { pairingDeadline = 0; pair?.Exchange.Cancel(); pair = null; } Changed?.Invoke(); }
    public void ConfirmPairing(string displayedCode)
    {
        lock (gate) { RequireWindow(); var current = pair ?? throw new InvalidOperationException(); current.Exchange.ConfirmLocal(displayedCode, true); SaveIfComplete(current); }
        Changed?.Invoke();
    }
    private void RequireWindow() { if (Environment.TickCount64 >= pairingDeadline || failed >= 5) throw new UnauthorizedAccessException(); }
    private void SaveIfComplete(PairSession current)
    {
        if (current.Exchange.Complete) { store.SavePeer(new(current.Client, null)); Changed?.Invoke(); }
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
                var id = Protocol.Id(); pair = new(id, client, new(id, identity.Hello, client));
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
        var peer = store.Peers().SingleOrDefault(p => p.Hello.DeviceId == signed.DeviceId) ?? throw new UnauthorizedAccessException();
        lock (gate)
        {
            if (!challenges.Remove(signed.Nonce, out var challenge) || challenge.Device != signed.DeviceId || challenge.Deadline <= Environment.TickCount64 ||
                !DeviceIdentity.Verify(peer.Hello.PublicKey, Protocol.RequestProof(identity.Hello.DeviceId, action, signed.Nonce, signed.Body), signed.Signature)) throw new UnauthorizedAccessException();
        }
        if (action == "exchange")
        {
            var request = Protocol.Decode<ExchangeRequest>(signed.Body);
            Protocol.Require(request.Cursors.Count <= 256 && request.Cursors.All(p => Protocol.ValidId(p.Key) && p.Value is >= 0 and <= Protocol.IntegerLimit) && request.Changes.Count <= 64);
            store.Receive(request.Changes); var changes = store.Changes(request.Cursors);
            if (changes.Count == 0 && request.Wait)
            {
                for (var i = 0; i < 25 && changes.Count == 0; i++) { await Task.Delay(1000, token); if (!store.Peers().Any(p => p.Hello.DeviceId == signed.DeviceId)) throw new UnauthorizedAccessException(); changes = store.Changes(request.Cursors); }
            }
            return Protocol.Encode(new ExchangeResult(store.Cursors(), changes));
        }
        if (action == "payload")
        {
            var request = Protocol.Decode<PayloadRequest>(signed.Body); var data = store.ReadPayload(request.Hash, request.Offset, request.Count);
            return Protocol.Encode(new PayloadResult(data is null ? null : Convert.ToBase64String(data)));
        }
        throw new InvalidDataException();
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
    public async Task<Dictionary<string, long>> Exchange(ISyncReplica local, Dictionary<string, long> remoteCursors, bool wait, CancellationToken token)
    {
        var outgoing = local.Changes(remoteCursors);
        var response = Protocol.Decode<ExchangeResult>(await Call("exchange", Protocol.Encode(new ExchangeRequest(local.Cursors(), outgoing, wait && outgoing.Count == 0)), token));
        local.Receive(response.Changes); return response.Cursors;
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
