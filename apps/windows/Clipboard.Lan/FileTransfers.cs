
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;

namespace Clip.Lan;

public sealed record FileInvite(string Id, string Name, long? Size);
public sealed record FileTransferInfo(FileInvite File, string Sender, string Recipient, long ExpiresAt, string State, long Bytes = 0);
public sealed record FileTransferQuery(string? Revision = null);
public sealed record FileTransferSnapshot(string Revision, FileTransferInfo[] Transfers);

public interface IFileDestination : IDisposable
{
    Stream Stream { get; }
    void Commit();
}

public sealed class FileTransfers(Func<long>? time = null)
{
    public const long Limit = 1L << 30;
    public static readonly TimeSpan Idle = TimeSpan.FromSeconds(60);
    private readonly object gate = new();
    private readonly Dictionary<string, Entry> entries = [];
    private TaskCompletionSource changed = NewSignal();
    private string revision = Protocol.Id();
    private bool enabled;
    private readonly Func<long> clock = time ?? (() => Environment.TickCount64);
    public event Action? Changed;
    public event Action<string>? Contact;
    public event Action<string,bool>? ClientVersions;

    private sealed class Entry(FileTransferInfo info, long now)
    {
        public FileTransferInfo Info = info;
        public long Expires = now + 600000;
        public long Activity = now;
        public Stream? Source;
        public IFileDestination? Target;
        public CancellationTokenSource? Active;
        public TaskCompletionSource? Streaming;
    }

    private static TaskCompletionSource NewSignal() => new(TaskCreationOptions.RunContinuationsAsynchronously);
    private void Signal()
    {
        revision = Protocol.Id();
        var previous = changed;
        changed = NewSignal();
        previous.TrySetResult();
        Changed?.Invoke();
    }

    public void Start() { lock (gate) enabled = true; }

    public void Stop()
    {
        lock (gate)
        {
            enabled = false;
            foreach (var entry in entries.Values.Where(e => !Terminal(e.Info.State))) Finish(entry, "cancelled");
            Signal();
        }
    }

    public FileTransferInfo[] LocalSnapshot()
    {
        lock (gate) return entries.Values.Select(e => e.Info).Reverse().ToArray();
    }

    public void Sweep()
    {
        lock (gate)
        {
            var now = clock();
            foreach (var entry in entries.Values)
            {
                if (entry.Info.State == "pending" && now >= entry.Expires) Finish(entry, "expired");
                if ((entry.Info.State is "accepted" or "transferring") && now - entry.Activity >= Idle.TotalMilliseconds ||
                    entry.Info.State == "delivered" && now - entry.Activity >= TimeSpan.FromHours(24).TotalMilliseconds)
                    Finish(entry, "failed");
            }
        }
    }

    public FileTransferInfo Offer(string local, string peer, FileInvite file, Stream source)
    {
        lock (gate)
        {
            var entry = Create(local, peer, file);
            entry.Source = source;
            Signal();
            return entry.Info;
        }
    }

    public void AcceptUpload(string id, IFileDestination target)
    {
        lock (gate)
        {
            var entry = Find(id);
            Protocol.Require(entry.Source is null && entry.Info.State == "pending");
            entry.Target = target;
            Change(entry, "accepted");
        }
    }

    public void LocalDecision(string id, string action)
    {
        lock (gate) Decide(Find(id), action);
    }

    private Entry Create(string sender, string recipient, FileInvite file)
    {
        Protocol.Require(enabled && Valid(file));
        Sweep();
        Protocol.Require(entries.Values.Count(e => e.Info.State is "pending" or "accepted" or "transferring") < 64);
        if (entries.Count >= 256) entries.Remove(entries.First(e => Terminal(e.Value.Info.State) || e.Value.Info.State == "delivered").Key);
        var entry = new Entry(new(file, sender, recipient, DateTimeOffset.UtcNow.AddMinutes(10).ToUnixTimeMilliseconds(), "pending"), clock());
        entries.Add(file.Id, entry);
        return entry;
    }

    public static bool Valid(FileInvite file) => Protocol.ValidId(file.Id) && file.Name is { Length: > 0 and <= 255 } &&
        file.Name is not ("." or "..") && !file.Name.Any(c => char.IsControl(c) || c is '/' or '\\') &&
        file.Size is null or (>= 0 and <= Limit);

    private Entry Find(string id)
    {
        Sweep();
        Protocol.Require(enabled && Protocol.ValidId(id));
        return entries.GetValueOrDefault(id) ?? throw new UnauthorizedAccessException();
    }

    public static bool Terminal(string state) => state is "saved" or "rejected" or "cancelled" or "expired" or "failed";

    private void Change(Entry entry, string state)
    {
        entry.Activity = clock();
        entry.Info = entry.Info with { State = state };
        Signal();
    }

    private void Finish(Entry entry, string state)
    {
        if (state != "saved") entry.Active?.Cancel();
        if (entry.Active is null) Release(entry);
        Change(entry, state);
    }

    private static void Release(Entry entry)
    {
        entry.Source?.Dispose();
        entry.Target?.Dispose();
        entry.Source = null;
        entry.Target = null;
    }

    private FileTransferInfo Decide(Entry entry, string action)
    {
        var state = entry.Info.State;
        switch (action)
        {
            case "accept":
                if (state == "pending") Change(entry, "accepted");
                else Protocol.Require(state is "accepted" or "transferring" or "delivered" or "saved");
                break;
            case "reject":
                if (state == "pending") Finish(entry, "rejected");
                else Protocol.Require(state == "rejected");
                break;
            case "cancel":
            case "fail":
                if (!Terminal(state)) Finish(entry, action == "cancel" ? "cancelled" : "failed");
                break;
            case "saved":
                if (state == "delivered") Finish(entry, "saved");
                else Protocol.Require(state == "saved");
                break;
            default: throw new InvalidDataException();
        }
        return entry.Info;
    }

    private async Task<FileTransferInfo> Acknowledge(string peer, string id, CancellationToken token)
    {
        Entry entry;
        Task? streaming;
        lock (gate)
        {
            entry = Find(id);
            if (entry.Info.Recipient != peer) throw new UnauthorizedAccessException();
            streaming = entry.Streaming?.Task;
        }
        if (streaming is not null)
        {
            try { await streaming.WaitAsync(TimeSpan.FromSeconds(2), token); }
            catch (TimeoutException) { throw new InvalidDataException("Transfer body is still active"); }
        }
        lock (gate) return Decide(entry, "saved");
    }

    private async Task<FileTransferSnapshot> List(string peer, FileTransferQuery query, CancellationToken token)
    {
        Task? wait;
        lock (gate) wait = query.Revision == revision ? changed.Task : null;
        if (wait is not null)
        {
            try { await wait.WaitAsync(TimeSpan.FromSeconds(24), token); }
            catch (TimeoutException) { }
        }
        lock (gate)
        {
            Sweep();
            Protocol.Require(enabled);
            return new(revision, entries.Values.Select(e => e.Info)
                .Where(e => e.Sender == peer || e.Recipient == peer).ToArray());
        }
    }

    internal async Task Handle(HttpContext context, string action, string local, Func<string, SignedRequest, TrustedPeer> authenticate)
    {
        var binary = action is "download" or "upload";
        var method = action == "download" ? HttpMethods.Get : action == "upload" ? HttpMethods.Put : HttpMethods.Post;
        if (context.Request.Method != method) { context.Response.StatusCode = 405; return; }
        var request = context.Request;
        var feature = context.Features.Get<IHttpMaxRequestBodySizeFeature>();
        if (feature is not null) feature.MaxRequestBodySize = action == "upload" ? Limit : 16384;
        using var reader = new StreamReader(request.Body, new System.Text.UTF8Encoding(false, true));
        var signed = Protocol.Decode<SignedRequest>(binary
            ? System.Text.Encoding.UTF8.GetString(Convert.FromBase64String(request.Headers["X-Clip-Proof"].ToString()))
            : await reader.ReadToEndAsync(context.RequestAborted));
        var peer = authenticate("file-v1-" + action, signed).Hello;
        Contact?.Invoke(peer.DeviceId);
        if(peer.ListenPort==0) ClientVersions?.Invoke(peer.DeviceId,request.Headers["X-Clip-File-Versions"]=="1,2");
        context.Response.Headers.CacheControl = "no-store";
        if (binary)
        {
            await Transfer(context, action == "download", peer.DeviceId, Protocol.Decode<FileInvite>(signed.Body));
            return;
        }

        string result;
        if (action == "list")
            result = Protocol.Encode(await List(peer.DeviceId, Protocol.Decode<FileTransferQuery>(signed.Body), context.RequestAborted));
        else if (action == "saved")
            result = Protocol.Encode(await Acknowledge(peer.DeviceId, Protocol.Decode<string>(signed.Body), context.RequestAborted));
        else lock (gate)
        {
            Protocol.Require(enabled);
            if (action == "capabilities")
                result = Protocol.Encode(new { version = 1, limit = Limit });
            else if (action == "offer")
            {
                Protocol.Require(peer.ListenPort == 0);
                var file = Protocol.Decode<FileInvite>(signed.Body);
                if (file.Id is not null && entries.TryGetValue(file.Id, out var existing))
                {
                    if (existing.Info.Sender != peer.DeviceId || existing.Info.Recipient != local) throw new UnauthorizedAccessException();
                    Protocol.Require(existing.Info.File == file);
                    result = Protocol.Encode(existing.Info);
                }
                else
                {
                    var entry = Create(peer.DeviceId, local, file);
                    Signal();
                    result = Protocol.Encode(entry.Info);
                }
            }
            else
            {
                var entry = Find(Protocol.Decode<string>(signed.Body));
                var sender = entry.Info.Sender == peer.DeviceId;
                var recipient = entry.Info.Recipient == peer.DeviceId;
                if (action is "cancel" or "fail" ? !sender && !recipient : !recipient || entry.Info.Sender != local)
                    throw new UnauthorizedAccessException();
                result = Protocol.Encode(Decide(entry, action));
            }
        }
        context.Response.ContentType = "application/json; charset=utf-8";
        await context.Response.WriteAsync(result, context.RequestAborted);
    }

    private async Task Transfer(HttpContext context, bool download, string peer, FileInvite file)
    {
        Entry entry;
        CancellationTokenSource cancellation;
        lock (gate)
        {
            entry = Find(file.Id);
            if ((download ? entry.Info.Recipient : entry.Info.Sender) != peer) throw new UnauthorizedAccessException();
            Protocol.Require(entry.Info.File == file);
            if (entry.Info.State == "saved" && !download) { context.Response.StatusCode = 204; return; }
            Protocol.Require(entry.Info.State == "accepted" && (download ? entry.Source is not null : entry.Target is not null));
            if (!download && context.Request.ContentLength is { } length)
                Protocol.Require(length <= Limit && (file.Size is null || file.Size == length));
            cancellation = CancellationTokenSource.CreateLinkedTokenSource(context.RequestAborted);
            entry.Active = cancellation;
            entry.Streaming = NewSignal();
            Change(entry, "transferring");
        }

        try
        {
            if (download)
            {
                context.Response.ContentType = "application/octet-stream";
                context.Response.ContentLength = file.Size;
                await Copy(entry.Source!, context.Response.Body, file.Size, cancellation, Progress);
                lock (gate)
                {
                    cancellation.Token.ThrowIfCancellationRequested();
                    if (entry.Info.State == "transferring") Change(entry, "delivered");
                }
            }
            else
            {
                await Copy(context.Request.Body, entry.Target!.Stream, file.Size, cancellation, Progress);
                lock (gate)
                {
                    cancellation.Token.ThrowIfCancellationRequested();
                    entry.Target.Commit();
                    Change(entry, "saved");
                }
                context.Response.StatusCode = 204;
            }
        }
        finally
        {
            lock (gate)
            {
                entry.Active = null;
                cancellation.Dispose();
                Release(entry);
                if (entry.Info.State == "transferring") Finish(entry, "failed");
                entry.Streaming!.TrySetResult();
                entry.Streaming = null;
            }
        }

        void Progress(long bytes)
        {
            lock (gate)
            {
                if (entry.Info.State != "transferring") return;
                entry.Activity = clock();
                entry.Info = entry.Info with { Bytes = bytes };
            }
        }
    }

    public static async Task Copy(Stream source, Stream target, long? size, CancellationTokenSource cancellation, Action<long> progress)
    {
        var buffer = new byte[65536];
        long total = 0;
        while (true)
        {
            cancellation.CancelAfter(Idle);
            var read = await source.ReadAsync(buffer, cancellation.Token);
            if (read == 0) break;
            total += read;
            Protocol.Require(total <= (size ?? Limit));
            await target.WriteAsync(buffer.AsMemory(0, read), cancellation.Token);
            progress(total);
        }
        Protocol.Require(size is null || total == size);
        await target.FlushAsync(cancellation.Token);
    }
}
