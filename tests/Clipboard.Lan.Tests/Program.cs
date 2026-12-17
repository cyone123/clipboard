using Clip.Lan;
using System.Security.Cryptography;

if (args is ["--ios-probe"])
{
    await IosProbe.Listen();
    return;
}

if (args is ["--ios-vector", var output])
{
    IosProbe.WriteVector(output);
    return;
}

if (args.Length == 2 && args[0] == "--dav-server")
{
    await using var dav = new DavTestServer(); await dav.Start();
    using var seed = new TestReplica(new string('3',32)); seed.Copy("dotnet cloud 跨语言\r\n");
    using var seedTransport = new WebDavTransport(dav.Root,"test","secret",dav.Handler());
    var cloudEngine=new WebDavEngine(seed,seedTransport,"test",new string('3',32)); await cloudEngine.Run();
    File.WriteAllText(args[1], Protocol.Encode(new { root=dav.Root, certificate=Convert.ToBase64String(dav.Certificate.RawData) }));
    var expires=DateTime.UtcNow.AddMinutes(10);
    while(DateTime.UtcNow<expires) {
        await Task.Delay(500); await cloudEngine.Run();
        var text=Protocol.Utf8("Android cloud 跨语言\r\n");
        if(seed.Cursors().ContainsKey(new string('1',32)) && seed.Cursors().ContainsKey(new string('2',32)) && seed.ReadPayload(Protocol.Hash(text),0,Protocol.ChunkSize)?.SequenceEqual(text)==true)
            File.WriteAllText(args[1]+".verified","Android-to-dotnet events and UTF8 payload verified");
    }
    return;
}

if (args.Length == 2 && args[0] == "--interop-server")
{
    using var id = new DeviceIdentity(Protocol.Id(), "isolated interop server", ECDsa.Create(ECCurve.NamedCurves.nistP256));
    using var store = new TestReplica(id.Hello.DeviceId); store.Copy("跨语言 A\r\n");
    var endpoint = new SyncEndpoint(id, store); endpoint.OpenPairing();
    var confirmed = false;
    endpoint.Changed += () => { if (!confirmed && endpoint.PairCode is { } code) { confirmed = true; endpoint.ConfirmPairing(code); } };
    var files = new FileTransfers();
    files.Start();
    var download = System.Text.Encoding.UTF8.GetBytes("Windows → Android 跨语言");
    var seeded = new System.Collections.Concurrent.ConcurrentDictionary<string, byte>();
    files.Contact += peer =>
    {
        if (seeded.TryAdd(peer, 0))
            files.Offer(id.Hello.DeviceId, peer, new(Protocol.Id(), "windows.txt", download.Length), new MemoryStream(download));
    };
    var batches = new BatchTransfers(); batches.Start();
    var batchSeeded = new System.Collections.Concurrent.ConcurrentDictionary<string,byte>();
    var batchBytes = Protocol.Utf8("Windows → Android v2 跨语言");
    BatchItem[] batchItems = [new(Protocol.Id(),"directory","资料",null),new(Protocol.Id(),"directory","资料/空",null),new(Protocol.Id(),"file","资料/zero",0),new(Protocol.Id(),"file","资料/中文.txt",batchBytes.Length)];
    batches.Contact += peer => {
        if (batchSeeded.TryAdd(peer,0))
            for(var copy=0;copy<2;copy++) batches.Offer(id.Hello.DeviceId,peer,BatchContract.Summary(Protocol.Id(),batchItems),batchItems,item=>new MemoryStream(item.Path.EndsWith("zero")?[]:batchBytes));
    };
    var batchTarget = args[1]+".v2"; Directory.CreateDirectory(batchTarget);
    await using var host = await LanHttpsHost.Start(id, endpoint.Dispatch, 0, true, files, endpoint.Authenticate,batches);
    File.WriteAllText(args[1], Protocol.Encode(new { address = host.Address.ToString(), hello = id.Hello, batchTarget }));
    Console.WriteLine("Isolated interop server ready");
    var batchFolders=new Dictionary<string,BatchFolder>();
    var until = DateTime.UtcNow.AddMinutes(5);
    while (DateTime.UtcNow < until)
    {
        foreach (var row in files.LocalSnapshot().Where(row => row.Sender != id.Hello.DeviceId && row.State == "pending"))
            files.AcceptUpload(row.File.Id, new InteropFileDestination(args[1] + ".upload"));
        foreach(var batch in batches.Snapshot().Where(x=>x.Sender!=id.Hello.DeviceId && x.State=="pending"))
        {
            var items=batches.Items(batch.Task.Id); var reuse=batch.Task.RetryOf is {} previous?batchFolders.GetValueOrDefault(previous)?.Mapping:null;var folder=new BatchFolder(batchTarget,items,reuse:reuse);batchFolders[batch.Task.Id]=folder;
            batches.Accept(batch.Task.Id,folder.Prepare);
            foreach(var item in items.Where(x=>x.Kind=="directory").OrderBy(x=>x.Path.Count(c=>c=='/')))
                batches.LocalResult(batch.Task.Id,new(item.Id,"saved",SavedPath:folder.CreateDirectory(item)));
        }
        batches.Sweep();
        files.Sweep();
        await Task.Delay(100);
    }
    return;
}

var passed = 0;
void Check(bool value, string message) { if (!value) throw new Exception(message); Console.WriteLine("PASS " + message); passed++; }
void Reject(Action action, string message) { try { action(); } catch (Exception e) when (e is InvalidDataException or InvalidOperationException or System.Text.Json.JsonException or CryptographicException) { Check(true, message); return; } throw new Exception(message); }
using var a = new DeviceIdentity(Protocol.Id(), "server", ECDsa.Create(ECCurve.NamedCurves.nistP256));
using var b = new DeviceIdentity(Protocol.Id(), "client", ECDsa.Create(ECCurve.NamedCurves.nistP256));
long now = 0;
var session = Protocol.Id(); var left = new PairingExchange(session, a.Hello, b.Hello, () => now); var right = new PairingExchange(session, a.Hello, b.Hello, () => now);
Reject(() => left.Reveal(), "cannot reveal before commitment");
left.ReceiveCommitment(right.Commitment); right.ReceiveCommitment(left.Commitment);
left.ReceiveReveal(right.Reveal()); right.ReceiveReveal(left.Reveal());
Check(left.Code(true) == right.Code(false), "pairing code agrees across roles");
left.ConfirmLocal(left.Code(true), true); Check(!left.Complete, "single-sided confirmation cannot grant trust"); left.ConfirmRemote(); Check(left.Complete, "both confirmations complete");
Reject(() => left.ReceiveReveal(right.Nonce), "duplicate reveal rejected");
now = 120000; Reject(() => right.Code(false), "pairing expiration uses monotonic clock");
var proof = Protocol.RequestProof(a.Hello.DeviceId, "changes", new string('a', 64), "{}");
Check(DeviceIdentity.Verify(b.Hello.PublicKey, proof, b.Sign(proof)), "DER ECDSA request proof");
Check(!DeviceIdentity.Verify(a.Hello.PublicKey, proof, b.Sign(proof)), "wrong identity rejected");
var replay = new ReplayWindow(); Check(replay.Accept(new string('a', 64), 0) && !replay.Accept(new string('a', 64), 1), "request replay rejected");
Reject(() => Protocol.Decode<Dictionary<string, long>>("{\"seq\":1,\"seq\":2}"), "duplicate JSON keys rejected before interpretation");
Reject(() => Protocol.Decode<Dictionary<string, long>>("{} {}"), "trailing JSON data rejected");
foreach (var fixture in System.Text.Json.JsonDocument.Parse(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "fixtures", "changes.v1.json"))).RootElement.EnumerateArray())
{
    var value = fixture.GetProperty("change").GetRawText(); var valid = fixture.GetProperty("valid").GetBoolean();
    if (valid) { Protocol.Decode<Change>(value).Validate(); Check(true, fixture.GetProperty("name").GetString()!); }
    else Reject(() => Protocol.Decode<Change>(value).Validate(), fixture.GetProperty("name").GetString()!);
}
Console.WriteLine($"LAN checks passed: {passed}");
await using (var host = await LanHttpsHost.Start(a, (action, body, token) => Task.FromResult(Protocol.Encode(a.Hello)), 0, true))
{
    using var candidate = new LanHttpsClient(host.Address, null, true);
    var hello = Protocol.Decode<PeerHello>(await candidate.Call("hello", "{}"));
    Check(candidate.CandidateKey == hello.PublicKey && hello.PublicKey == a.Hello.PublicKey, "real Kestrel TLS candidate key bound to hello");
    using var pinned = new LanHttpsClient(host.Address, a.Hello.PublicKey);
    Check(Protocol.Decode<PeerHello>(await pinned.Call("hello", "{}")).DeviceId == a.Hello.DeviceId, "real pinned HTTPS succeeds");
    using var wrong = new LanHttpsClient(host.Address, b.Hello.PublicKey);
    var rejected = false; try { await wrong.Call("hello", "{}"); } catch (HttpRequestException) { rejected = true; }
    Check(rejected, "real TLS rejects substituted pinned key");
}
StoreChecks.Run(Check);
await EndpointChecks.Run(Check);
BatchContractChecks.Run(Check);
await BatchTransferChecks.Run(Check);
await BatchRecoveryChecks.Run(Check);
await BatchBoundaryChecks.Run(Check);
await BatchCompatibilityChecks.Run(Check);
await BatchFailureChecks.Run(Check);
await FileTransferChecks.Run(Check, args.Contains("--file-transfer-limit"));
await BlobChecks.Run(Check);
RealtimeChecks.Run(Check);
LanSettingsChecks.Run(Check);
await DavChecks.Run(Check);
await DavStoreChecks.Run(Check);
await DavEngineChecks.Run(Check);
await DavBlobChecks.Run(Check);
await DavGateChecks.Run(Check);
await DavScaleChecks.Run(Check);
Console.WriteLine($"LAN total checks passed: {passed}");
