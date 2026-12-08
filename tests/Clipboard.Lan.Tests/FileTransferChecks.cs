
using System.Net;
using System.Security.Cryptography;
using Clip.Lan;

internal static class FileTransferChecks
{
    internal static async Task Run(Action<bool, string> check, bool measureLimit = false)
    {
        const string sender = "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";
        const string recipient = "bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb";
        using var ownKey = new DeviceIdentity(sender, "sender", ECDsa.Create(ECCurve.NamedCurves.nistP256));
        using var peerKey = new DeviceIdentity(recipient, "receiver", ECDsa.Create(ECCurve.NamedCurves.nistP256));
        using var otherKey = new DeviceIdentity(Protocol.Id(), "other", ECDsa.Create(ECCurve.NamedCurves.nistP256));
        using var replica = new TestReplica(sender);
        replica.SavePeer(new(peerKey.Hello, null));
        replica.SavePeer(new(otherKey.Hello, null));
        long now = 0;
        var transfers = new FileTransfers(() => now);
        transfers.Start();
        var endpoint = new SyncEndpoint(ownKey, replica);
        await using var host = await LanHttpsHost.Start(ownKey, endpoint.Dispatch, 0, true, transfers, endpoint.Authenticate);
        using var client = new FileTransferConnection(peerKey, new(ownKey.Hello, host.Address.ToString()));
        using var wrong = new FileTransferConnection(otherKey, new(ownKey.Hello, host.Address.ToString()));
        using var tokenSource = new CancellationTokenSource(TimeSpan.FromMinutes(2));
        var token = tokenSource.Token;
        var bytes = RandomNumberGenerator.GetBytes(800000);
        var id = Protocol.Id();
        var file = new FileInvite(id, "跨语言 test.bin", bytes.Length);
        var opened = new MemoryStream(bytes);
        var baseline = await client.Call<FileTransferSnapshot>("list", new FileTransferQuery(), token);
        var waiting = client.Call<FileTransferSnapshot>("list", new FileTransferQuery(baseline.Revision), token);
        transfers.Offer(sender, recipient, file, opened);
        check((await waiting).Transfers.Single().File == file, "file invitation wakes HTTPS long poll");
        check((await wrong.Call<FileTransferSnapshot>("list", new FileTransferQuery(), token)).Transfers.Length == 0, "file list is scoped to the paired device");
        check(await Denied(() => wrong.Call<FileTransferInfo>("accept", id, token), HttpStatusCode.Forbidden), "unrelated peer cannot accept invitation");
        check(await Denied(() => client.Call<FileTransferInfo>("saved", id, token), HttpStatusCode.BadRequest), "pending transfer cannot acknowledge");
        using var received = new MemoryStream();
        check(await Denied(() => client.Download(file, received, _ => { }, token), HttpStatusCode.BadRequest), "payload unavailable before acceptance");
        var accepted = await client.Call<FileTransferInfo>("accept", id, token);
        check(accepted.State == "accepted" && (await client.Call<FileTransferInfo>("accept", id, token)).State == "accepted", "accept is idempotent");
        check(await Denied(() => client.Download(file with { Size = file.Size - 1 }, received, _ => { }, token), HttpStatusCode.BadRequest), "signed file declaration must match invitation");
        await client.Download(file, received, _ => { }, token);
        check(received.ToArray().SequenceEqual(bytes), "Windows pull streams more than a clipboard chunk byte for byte");
        var saved = await client.Call<FileTransferInfo>("saved", id, token);
        check(saved.State == "saved" && (await client.Call<FileTransferInfo>("saved", id, token)).State == "saved" && !opened.CanRead, "receipt is idempotent and source handle is released");
        check(!FileTransfers.Valid(file with { Size = FileTransfers.Limit + 1 }), "declared file over 1 GiB is rejected");
        if (measureLimit)
        {
            var large = new FileInvite(Protocol.Id(), "limit.bin", FileTransfers.Limit);
            using var pattern = new ConstantStream(FileTransfers.Limit);
            transfers.Offer(sender, recipient, large, pattern);
            await client.Call<FileTransferInfo>("accept", large.Id, token);
            long sent = 0;
            var elapsed = System.Diagnostics.Stopwatch.StartNew();
            var pulling = client.Download(large, Stream.Null, progress => sent = progress, token);
            using var history = new SyncConnection(peerKey, new(ownKey.Hello, host.Address.ToString()));
            var exchange = Protocol.Decode<ExchangeResult>(await history.Call("exchange", Protocol.Encode(new ExchangeRequest([], [])), token));
            await pulling;
            check(exchange.Cursors.Count == 0, "clipboard exchange can run during a large file stream");
            var confirmed = await client.Call<FileTransferInfo>("saved", large.Id, token);
            check(sent == FileTransfers.Limit && confirmed.State == "saved", $"1 GiB streamed over loopback TLS in {elapsed.Elapsed.TotalSeconds:F2}s");
        }

        var stale = new FileInvite(Protocol.Id(), "expired.txt", 0);
        var staleSource = new MemoryStream();
        transfers.Offer(sender, recipient, stale, staleSource);
        now = 600001;
        transfers.Sweep();
        check(transfers.LocalSnapshot().First().State == "expired" && !staleSource.CanRead &&
            await Denied(() => client.Call<FileTransferInfo>("accept", stale.Id, token), HttpStatusCode.BadRequest),
            "expired file releases source and cannot accept");

        var cancelled = new FileInvite(Protocol.Id(), "cancelled.txt", 0);
        var cancelledSource = new MemoryStream();
        transfers.Offer(sender, recipient, cancelled, cancelledSource);
        check((await client.Call<FileTransferInfo>("reject", cancelled.Id, token)).State == "rejected" && !cancelledSource.CanRead,
            "reject releases file without reading");
        replica.RemovePeer(recipient);
        check(await Denied(() => client.Call<FileTransferSnapshot>("list", new FileTransferQuery(), token), HttpStatusCode.Forbidden),
            "revoked peer cannot obtain a file request challenge");
        transfers.Stop();
    }

    private static async Task<bool> Denied(Func<Task> operation, HttpStatusCode status)
    {
        try { await operation(); return false; }
        catch (HttpRequestException error) { return error.StatusCode == status; }
    }

    private sealed class ConstantStream(long size) : Stream
    {
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => size;
        public override long Position { get; set; }
        public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));
        public override int Read(Span<byte> buffer)
        {
            var count = (int)Math.Min(buffer.Length, size - Position);
            buffer[..count].Fill(0xb6);
            Position += count;
            return count;
        }
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) =>
            ValueTask.FromResult(Read(buffer.Span));
        public override void Flush() => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
