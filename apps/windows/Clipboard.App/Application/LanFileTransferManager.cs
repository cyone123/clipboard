
using System.Collections.Concurrent;
using System.Net;
using Clip.Lan;

namespace Clip;

internal sealed partial class LanFileTransferManager
{
    private readonly DeviceIdentity identity;
    private readonly HistoryRepository repository;
    private readonly Func<WindowsDnsSd.Found[]> discover;
    private readonly Func<string, bool> syncConnected;
    internal FileTransfers Server { get; } = new();
    internal LanBatchManager Batch { get; }
    private readonly ConcurrentDictionary<string, FileTransferInfo> incoming = new();
    private readonly ConcurrentDictionary<string, CancellationTokenSource> active = new();
    private readonly ConcurrentDictionary<string, string> sources = new();
    private readonly ConcurrentDictionary<string, string> saved = new();
    private readonly ConcurrentDictionary<string, string> receipts = new();
    private readonly ConcurrentDictionary<string, string> availability = new();
    private readonly ConcurrentDictionary<string, long> contacts = new();
    private readonly Dictionary<string, string> partials = [];
    private readonly object journalGate = new();
    private readonly FileTransferInfo[] recovered;
    private string? lastHistory;
    private CancellationToken lifetime;
    internal event Action? Changed;
    internal LanFileTransferManager(DeviceIdentity identity, HistoryRepository repository,
        Func<WindowsDnsSd.Found[]>? discover = null, Func<string, bool>? syncConnected = null)
    {
        this.identity = identity;
        this.repository = repository;
        Batch = new(identity,repository); Batch.Changed += () => Changed?.Invoke();
        Server.ClientVersions += Batch.ObserveVersion;
        this.discover = discover ?? (() => []);
        this.syncConnected = syncConnected ?? (_ => false);
        var restored = ReadJournal<JournalRow[]>("history") ?? [];
        foreach (var row in restored)
        {
            var id = row.Info.File.Id;
            if (row.Source is not null) sources[id] = row.Source;
            if (row.Saved is not null) saved[id] = row.Saved;
            if (row.Receipt is not null) receipts[id] = row.Receipt;
        }
        recovered = restored.Select(x => FileTransfers.Terminal(x.Info.State) ? x.Info : x.Info with { State = "failed" }).ToArray();
        foreach (var (id, path) in ReadJournal<Dictionary<string, string>>("partials") ?? [])
        {
            if (!Protocol.ValidId(id) || Path.GetFileName(path) != $".clip-{id}.part") continue;
            try { File.Delete(path); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException) { partials[id] = path; }
        }
        repository.SetSetting("file-transfer.partials", Protocol.Encode(partials));
        Server.Changed += () => Changed?.Invoke();
        Server.Contact += id => contacts[id] = Environment.TickCount64;
    }
    internal string LocalId => remote?.State.Transfers?.LocalId ?? identity.Hello.DeviceId;
    internal IReadOnlyList<TrustedPeer> Peers => remote is not null ? remote.Call<Clip.Lan.TrustedPeer[]>("peers") : repository.Peers();
    internal FileTransferInfo[] Rows => remote?.State.Transfers?.Rows ?? Server.LocalSnapshot().Concat(incoming.Values).Concat(recovered)
        .DistinctBy(x => x.File.Id).OrderByDescending(x => !FileTransfers.Terminal(x.State)).ThenByDescending(x => x.ExpiresAt).Take(256).ToArray();
    private sealed record JournalRow(FileTransferInfo Info, string? Source, string? Saved, string? Receipt);

    private T? ReadJournal<T>(string name) where T : class
    {
        try { return repository.GetSetting("file-transfer." + name) is { } data ? Protocol.Decode<T>(data) : null; }
        catch (Exception error) when (error is InvalidDataException or System.Text.Json.JsonException) { return null; }
    }

    private void Persist()
    {
        var current = Rows.Select(x => new JournalRow(x with { Bytes = 0 }, Source(x.File.Id), Saved(x.File.Id),
            receipts.GetValueOrDefault(x.File.Id))).ToArray();
        lock (journalGate)
        {
            var json = Protocol.Encode(current);
            if (json == lastHistory) return;
            repository.SetSetting("file-transfer.history", json);
            lastHistory = json;
        }
    }

    private void RecordPartial(string id, string? path)
    {
        lock (journalGate)
        {
            if (path is null) partials.Remove(id);
            else partials[id] = path;
            repository.SetSetting("file-transfer.partials", Protocol.Encode(partials));
        }
    }
    internal string? Source(string id) => remote is not null ? remote.State.Transfers!.Sources.GetValueOrDefault(id) : sources.GetValueOrDefault(id);
    internal string? Saved(string id) => remote is not null ? remote.State.Transfers!.Saved.GetValueOrDefault(id) : saved.GetValueOrDefault(id);
    internal string PeerLabel(TrustedPeer peer)
    {
        if(remote is not null) return remote.State.Transfers!.Labels.GetValueOrDefault(peer.Hello.DeviceId,peer.Hello.Name);
        var status = Legacy(peer) ? "需要更新 Clip" : availability.GetValueOrDefault(peer.Hello.DeviceId) ??
            (Connected(peer.Hello.DeviceId) ? "可接收" : "等待设备连接");
        return $"{peer.Hello.Name} · {(peer.Hello.ListenPort == 0 ? "Android" : "Windows")} · {status}";
    }
    internal bool Legacy(TrustedPeer peer) => remote is not null ? remote.State.Transfers!.Legacy.GetValueOrDefault(peer.Hello.DeviceId) : availability.GetValueOrDefault(peer.Hello.DeviceId) == "需要更新 Clip";
    private bool Connected(string id) => contacts.TryGetValue(id, out var time) && Environment.TickCount64 - time < 55000;
    internal bool WaitingForPeer(FileTransferInfo row) => remote is not null ? remote.State.Transfers!.Waiting.GetValueOrDefault(row.File.Id) : !Connected(row.Recipient);
    internal string Name(string id) => Peers.FirstOrDefault(p => p.Hello.DeviceId == id)?.Hello.Name ?? "设备";
    internal string DefaultDirectory
    {
        get => remote?.State.Transfers?.Directory ?? repository.GetSetting("file-transfer.directory") ?? InitialDirectory;
        set { if(remote is not null) remote.Call<bool>("files.directory",value); else repository.SetSetting("file-transfer.directory",value); }
    }
    internal string InitialDirectory => Path.Combine(Downloads(), "Clip");

    private static string Downloads()
    {
        var id = new Guid("374DE290-123F-4565-9164-39C4925E467B");
        if (SHGetKnownFolderPath(in id, 0, 0, out var result) != 0)
            return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads");
        try { return System.Runtime.InteropServices.Marshal.PtrToStringUni(result)!; }
        finally { System.Runtime.InteropServices.Marshal.FreeCoTaskMem(result); }
    }

    [System.Runtime.InteropServices.DllImport("shell32.dll")]
    private static extern int SHGetKnownFolderPath(in Guid id, uint flags, nint token, out nint path);

    internal FileStream OpenSource(string path)
    {
        if (Directory.Exists(path)) throw new IOException("首版仅支持发送单个文件。");
        var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 65536, FileOptions.Asynchronous | FileOptions.SequentialScan);
        if (stream.Length <= FileTransfers.Limit) return stream;
        stream.Dispose();
        throw new IOException("文件超过 1 GiB 上限。");
    }

    internal void Offer(string path, FileStream source, TrustedPeer peer)
    {
        if(remote is not null) { remote.Call<bool>("files.offer",new OfferFile(path,peer.Hello.DeviceId)); source.Dispose(); return; }
        var id = Protocol.Id();
        if (lifetime.IsCancellationRequested || !Peers.Any(p => p.Hello.DeviceId == peer.Hello.DeviceId))
            throw new IOException("LAN 已关闭或设备已取消配对。");
        Server.Offer(LocalId, peer.Hello.DeviceId, new(id, Path.GetFileName(path), source.Length), source);
        sources[id] = path;
        Changed?.Invoke();
    }

    internal async Task Run(CancellationToken token)
    {
        lifetime = token;
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(1));
        var watchers = new Dictionary<string, (string Address, CancellationTokenSource Stop, Task Task)>();
        try
        {
            do
            {
                Server.Sweep();
                var peers = Peers;
                foreach (var phone in peers.Where(p => p.Hello.ListenPort == 0))
                {
                    var id = phone.Hello.DeviceId;
                    if (Connected(id)) availability[id] = "可接收";
                    else if (syncConnected(id) && !contacts.ContainsKey(id))
                        availability.TryAdd(id, "版本待确认");
                    else availability.TryRemove(id, out _);
                }
                foreach (var id in availability.Keys)
                    if (!peers.Any(p => p.Hello.DeviceId == id)) availability.TryRemove(id, out _);
                var current = peers.Where(p => p.Address is not null && p.Hello.ListenPort != 0).Take(16)
                    .ToDictionary(p => p.Hello.DeviceId);
                foreach (var id in watchers.Keys.ToArray())
                {
                    var watcher = watchers[id];
                    if (current.GetValueOrDefault(id)?.Address == watcher.Address) continue;
                    watcher.Stop.Cancel();
                    await watcher.Task;
                    watcher.Stop.Dispose();
                    watchers.Remove(id);
                }
                foreach (var peer in current.Values)
                {
                    if (watchers.ContainsKey(peer.Hello.DeviceId)) continue;
                    var stop = CancellationTokenSource.CreateLinkedTokenSource(token);
                    watchers[peer.Hello.DeviceId] = (peer.Address!, stop, Watch(peer, stop.Token));
                }
                var keep = Rows.Select(x => x.File.Id).ToHashSet();
                foreach (var id in sources.Keys) if (!keep.Contains(id)) sources.TryRemove(id, out _);
                foreach (var id in saved.Keys) if (!keep.Contains(id)) saved.TryRemove(id, out _);
                Persist();
                Changed?.Invoke();
            } while (await timer.WaitForNextTickAsync(token));
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        finally
        {
            foreach (var watcher in watchers.Values) { watcher.Stop.Cancel(); await watcher.Task; watcher.Stop.Dispose(); }
            foreach (var row in incoming.Values.Where(x => !FileTransfers.Terminal(x.State)))
                incoming[row.File.Id] = row with { State = "cancelled" };
            Persist();
            Changed?.Invoke();
        }
    }

    private async Task Watch(TrustedPeer peer, CancellationToken token)
    {
        var failures = 0;
        while (!token.IsCancellationRequested)
        {
            try
            {
                using var client = new FileTransferConnection(identity, peer);
                var capabilities = await client.Call<System.Text.Json.JsonElement>("capabilities", new { }, token);
                Protocol.Require(capabilities.GetProperty("version").GetInt32() == 1);
                availability[peer.Hello.DeviceId] = "可接收";
                string? revision = null;
                while (!token.IsCancellationRequested)
                {
                    foreach (var receipt in receipts.Where(x => x.Value == peer.Hello.DeviceId))
                    {
                        try { await client.Call<FileTransferInfo>("saved", receipt.Key, token); }
                        catch (HttpRequestException e) when (e.StatusCode is HttpStatusCode.BadRequest or HttpStatusCode.Forbidden) { }
                        receipts.TryRemove(receipt.Key, out _);
                    }
                    var snapshot = await client.Call<FileTransferSnapshot>("list", new FileTransferQuery(revision), token);
                    revision = snapshot.Revision;
                    failures = 0;
                    var seen = new HashSet<string>();
                    foreach (var row in snapshot.Transfers.Where(r => r.Recipient == LocalId && r.Sender == peer.Hello.DeviceId && FileTransfers.Valid(r.File)))
                    {
                        var id = row.File.Id;
                        seen.Add(id);
                        if (active.TryGetValue(id, out var operation))
                        {
                            if (row.State is "cancelled" or "expired" or "failed")
                                try { operation.Cancel(); } catch (ObjectDisposedException) { }
                            continue;
                        }
                        if (!saved.ContainsKey(id))
                            incoming.AddOrUpdate(id, row, (_, old) => FileTransfers.Terminal(old.State) ? old : row);
                    }
                    foreach (var row in incoming.Values.Where(r => r.Sender == peer.Hello.DeviceId && !seen.Contains(r.File.Id)
                        && !active.ContainsKey(r.File.Id) && !FileTransfers.Terminal(r.State)))
                        incoming[row.File.Id] = row with { State = "expired" };
                    foreach (var row in incoming.Values.OrderByDescending(x => x.ExpiresAt).Skip(256))
                        if (FileTransfers.Terminal(row.State)) incoming.TryRemove(row.File.Id, out _);
                    Changed?.Invoke();
                }
            }
            catch (Exception) when (token.IsCancellationRequested) { return; }
            catch (HttpRequestException e) when (e.StatusCode == HttpStatusCode.NotFound)
            { availability[peer.Hello.DeviceId] = "需要更新 Clip"; }
            catch (Exception)
            {
                availability[peer.Hello.DeviceId] = "等待设备连接";
                foreach (var result in discover().Where(f => f.Name.StartsWith("Clip-" + peer.Hello.DeviceId[..8], StringComparison.OrdinalIgnoreCase)
                    && f.Address != peer.Address))
                {
                    try
                    {
                        var updated = peer with { Address = result.Address };
                        using var probe = new FileTransferConnection(identity, updated);
                        var capabilities = await probe.Call<System.Text.Json.JsonElement>("capabilities", new { }, token);
                        if (capabilities.GetProperty("version").GetInt32() != 1) continue;
                        token.ThrowIfCancellationRequested();
                        repository.SavePeer(updated);
                        return;
                    }
                    catch (Exception) when (!token.IsCancellationRequested) { }
                    catch (Exception) { return; }
                }
            }
            try { await Task.Delay(RetrySchedule.Delay(++failures, Random.Shared.NextDouble()), token); }
            catch (OperationCanceledException) { return; }
        }
    }

    internal async Task Decide(FileTransferInfo row, string action, string? directory = null)
    {
        if(remote is not null) { await remote.CallAsync<bool>("files.decide",new TransferDecision(row.File.Id,action,directory)); return; }
        var id = row.File.Id;
        var token = lifetime;
        if (!incoming.ContainsKey(id))
        {
            if (action != "accept") { Server.LocalDecision(id, action); return; }
            var target = Prepare(directory!, row.File);
            try { Server.AcceptUpload(id, target); }
            catch { target.Dispose(); throw; }
            return;
        }

        if (action == "cancel" && active.TryGetValue(id, out var download))
            try { download.Cancel(); } catch (ObjectDisposedException) { }
        var peer = Peers.Single(p => p.Hello.DeviceId == row.Sender);
        using var client = new FileTransferConnection(identity, peer);
        if (action != "accept")
        {
            incoming[id] = await client.Call<FileTransferInfo>(action, id, token);
            Changed?.Invoke();
            return;
        }

        using var targetFile = Prepare(directory!, row.File);
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(token);
        if (!active.TryAdd(id, cancellation)) return;
        try
        {
            await client.Call<FileTransferInfo>("accept", id, cancellation.Token);
            incoming[id] = row with { State = "transferring" };
            Changed?.Invoke();
            await client.Download(row.File, targetFile.Stream, bytes => incoming[id] = incoming[id] with { Bytes = bytes }, cancellation.Token);
            cancellation.Token.ThrowIfCancellationRequested();
            targetFile.Commit();
            incoming[id] = incoming[id] with { State = "saved" };
            receipts[id] = peer.Hello.DeviceId;
            Persist();
            try
            {
                await client.Call<FileTransferInfo>("saved", id, token);
                receipts.TryRemove(id, out _);
            }
            catch (Exception) { }
        }
        catch
        {
            incoming[id] = incoming[id] with { State = cancellation.IsCancellationRequested ? "cancelled" : "failed" };
            if (!token.IsCancellationRequested)
                try { await client.Call<FileTransferInfo>("fail", id, token); } catch (Exception) { }
            throw;
        }
        finally { active.TryRemove(id, out _); Changed?.Invoke(); }
    }

    private WindowsDestination Prepare(string directory, FileInvite file) =>
        new(directory, file, path => saved[file.Id] = path, path => RecordPartial(file.Id, path));

    private sealed class WindowsDestination : IFileDestination
    {
        private readonly string directory;
        private readonly string name;
        private readonly string temporary;
        private readonly FileStream stream;
        private readonly Action<string> saved;
        private readonly Action<string?> record;

        internal WindowsDestination(string directory, FileInvite file, Action<string> saved, Action<string?> record)
        {
            this.directory = Path.GetFullPath(directory);
            this.saved = saved;
            this.record = record;
            name = string.Concat(file.Name.Select(c => Path.GetInvalidFileNameChars().Contains(c) ? '_' : c)).Trim().TrimEnd('.');
            if (name.Length == 0) name = "文件";
            var stem = name.Split('.')[0].TrimEnd();
            if (System.Text.RegularExpressions.Regex.IsMatch(stem, @"^(CON|PRN|AUX|NUL|CONIN\$|CONOUT\$|COM[1-9¹²³]|LPT[1-9¹²³])$", System.Text.RegularExpressions.RegexOptions.IgnoreCase))
                name = "_" + name;
            if (name.Length > 220) name = name[..220];
            if (!Directory.Exists(this.directory)) throw new IOException("保存目录不可用，请选择其他目录。");
            if (file.Size is { } size && new DriveInfo(Path.GetPathRoot(this.directory)!).AvailableFreeSpace < size)
                throw new IOException("保存目录空间不足。");
            temporary = Path.Combine(this.directory, $".clip-{file.Id}.part");
            stream = new(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None, 65536, FileOptions.Asynchronous);
            try { record(temporary); }
            catch { Dispose(); throw; }
        }

        public Stream Stream => stream;

        public void Commit()
        {
            stream.Flush(true);
            stream.Dispose();
            var extension = Path.GetExtension(name);
            var stem = Path.GetFileNameWithoutExtension(name);
            for (var index = 0; ; index++)
            {
                var path = Path.Combine(directory, index == 0 ? name : $"{stem} ({index}){extension}");
                try { File.Move(temporary, path); }
                catch (IOException) when (File.Exists(path) || Directory.Exists(path)) { continue; }
                saved(path);
                return;
            }
        }

        public void Dispose()
        {
            stream.Dispose();
            try { File.Delete(temporary); record(null); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or Microsoft.Data.Sqlite.SqliteException) { }
        }
    }
}
