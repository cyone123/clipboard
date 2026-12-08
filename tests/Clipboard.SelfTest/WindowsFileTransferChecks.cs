
using Clip;
using Clip.Lan;
using System.Security.Cryptography;

internal static class WindowsFileTransferChecks
{
    internal static async Task Run(Action<bool, string> check)
    {
        var root = Path.Combine(Path.GetTempPath(), "ClipSelfTest", Protocol.Id());
        var sourceDirectory = Directory.CreateDirectory(Path.Combine(root, "source")).FullName;
        var targetDirectory = Directory.CreateDirectory(Path.Combine(root, "destination")).FullName;
        var senderStore = new HistoryRepository(Path.Combine(root, "sender"));
        var receiverStore = new HistoryRepository(Path.Combine(root, "receiver"));
        using var senderId = new DeviceIdentity(Protocol.Id(), "sending Windows", ECDsa.Create(ECCurve.NamedCurves.nistP256));
        using var receiverId = new DeviceIdentity(Protocol.Id(), "receiving Windows", ECDsa.Create(ECCurve.NamedCurves.nistP256));
        senderId.SetListenPort(Protocol.Port);
        receiverId.SetListenPort(Protocol.Port);
        var sender = new LanFileTransferManager(senderId, senderStore);
        var receiver = new LanFileTransferManager(receiverId, receiverStore);
        var sync = new SyncEndpoint(senderId, senderStore);
        sender.Server.Start();
        receiver.Server.Start();
        await using var host = await LanHttpsHost.Start(senderId, sync.Dispatch, 0, true, sender.Server, sync.Authenticate);
        receiverStore.SavePeer(new(senderId.Hello, host.Address.ToString()));
        var target = new TrustedPeer(receiverId.Hello, null);
        senderStore.SavePeer(target);
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var job = receiver.Run(stop.Token);
        try
        {
            receiver.DefaultDirectory = targetDirectory;
            var source = Path.Combine(sourceDirectory, "相同名称.bin");
            await File.WriteAllTextAsync(source, "old clipboard path");
            await File.WriteAllTextAsync(Path.Combine(targetDirectory, Path.GetFileName(source)), "existing file");
            var bytes = RandomNumberGenerator.GetBytes(2 * 1024 * 1024);
            await File.WriteAllBytesAsync(source, bytes, stop.Token);
            var handle = sender.OpenSource(source);
            sender.Offer(source, handle, target);
            var invite = await WaitForInvite(receiver, stop.Token);
            var refusedWrite = false;
            try { await File.AppendAllTextAsync(source, "unexpected", stop.Token); }
            catch (IOException) { refusedWrite = true; }
            check(refusedWrite, "Windows offered path holds a read handle and prevents writes");

            var unavailable = false;
            try { await receiver.Decide(invite, "accept", Path.Combine(root, "missing")); }
            catch (IOException) { unavailable = true; }
            check(unavailable && sender.Server.LocalSnapshot().Single().State == "pending", "unavailable Windows destination leaves invitation pending");

            await receiver.Decide(invite, "accept", targetDirectory);
            var savedPath = receiver.Saved(invite.File.Id);
            check(savedPath == Path.Combine(targetDirectory, "相同名称 (1).bin") &&
                (await File.ReadAllBytesAsync(savedPath!, stop.Token)).SequenceEqual(bytes), "Windows saves current source bytes under a distinct file name");
            check(await File.ReadAllTextAsync(Path.Combine(targetDirectory, Path.GetFileName(source))) == "existing file", "Windows preserves existing destination");
            check(!Directory.EnumerateFiles(targetDirectory, "*.part").Any() &&
                sender.Server.LocalSnapshot().Single().State == "saved", "Windows completes only after receiver saves and leaves no partial files");
            check(new LanFileTransferManager(receiverId, receiverStore).DefaultDirectory == targetDirectory, "Windows default save directory is persisted");
        }
        finally
        {
            stop.Cancel();
            await job;
            receiver.Server.Stop();
            sender.Server.Stop();
        }
    }

    private static async Task<FileTransferInfo> WaitForInvite(LanFileTransferManager receiver, CancellationToken token)
    {
        while (true)
        {
            if (receiver.Rows.FirstOrDefault(x => x.State == "pending") is { } invite) return invite;
            await Task.Delay(50, token);
        }
    }
}
