using Clip.Lan;
using System.Security.Cryptography;

internal static class IosProbe
{
    private static DeviceIdentity Identity(string name) =>
        new(Protocol.Id(), name, ECDsa.Create(ECCurve.NamedCurves.nistP256));

    public static void WriteVector(string output)
    {
        using var server = Identity("Windows");
        using var client = Identity("iPhone");
        var session = Protocol.Id();
        var left = new PairingExchange(session, server.Hello, client.Hello);
        var right = new PairingExchange(session, server.Hello, client.Hello);
        left.ReceiveCommitment(right.Commitment);
        right.ReceiveCommitment(left.Commitment);
        left.ReceiveReveal(right.Reveal());
        var body = Protocol.Encode(new PairValue(session, right.Commitment));
        var proof = Protocol.RequestProof(server.Hello.DeviceId, "pair-commit", session, body);
        using var store = new TestReplica(server.Hello.DeviceId);
        store.Copy("Swift ↔ .NET\r\n");
        File.WriteAllText(output, Protocol.Encode(new
        {
            server = server.Hello, client = client.Hello, session, clientNonce = right.Nonce,
            serverNonce = left.Nonce, serverCommit = left.Commitment, clientCommit = right.Commitment,
            code = left.Code(true), body, proof = Convert.ToBase64String(proof),
            change = Protocol.Encode(store.Changes(new()).Single())
        }));
    }

    public static async Task Listen()
    {
        using var identity = Identity("Clip iOS probe");
        using var store = new TestReplica(identity.Hello.DeviceId);
        var endpoint = new SyncEndpoint(identity, store);
        var verified = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        async Task<string> Dispatch(string action, string body, CancellationToken token)
        {
            if (action is not ("pair-start" or "pair-commit" or "pair-reveal" or "pair-confirm" or
                "pair-status" or "challenge" or "exchange")) throw new UnauthorizedAccessException();
            var response = await endpoint.Dispatch(action, body, token);
            if (action == "exchange") verified.TrySetResult();
            return response;
        }
        await using var host = await LanHttpsHost.Start(identity, Dispatch, 0);
        Console.WriteLine($"Use https://<LAN-IP>:{host.Address.Port}/ within 120 seconds.");
        endpoint.OpenPairing();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(120));
        try
        {
            while (endpoint.PairCode is null) await Task.Delay(100, timeout.Token);
            var code = endpoint.PairCode!;
            Console.WriteLine($"Compare with iPhone: {code}. Type yes only if both codes match.");
            if (await Console.In.ReadLineAsync().WaitAsync(timeout.Token) != "yes") return;
            endpoint.ConfirmPairing(code);
            await verified.Task.WaitAsync(timeout.Token);
            Console.WriteLine("PASS authenticated exchange received.");
            await Task.Delay(1000);
        }
        catch (OperationCanceledException) { Console.WriteLine("Pairing expired."); }
        finally { endpoint.CancelPairing(); }
    }
}
