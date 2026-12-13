using System.Security.Cryptography;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;

namespace Clip.Lan;

public sealed record BatchRequest(string Id, string Digest, string? Entry = null, int Index = 0, long Bytes = 0, string? Hash = null, string? Error = null)
{
    [System.Text.Json.Serialization.JsonIgnore]
    public BatchKey Key => new(Id, Digest, Entry);
}
public sealed record BatchJournal(BatchInfo Info, BatchItem[] Items);
public sealed record BatchList(bool Receive = true, bool Send = true);
public sealed record BatchStatus(BatchSummary Task, string Sender, string Recipient, long ExpiresAt, string State);
public sealed record BatchDetails(BatchStatus Status, BatchResult[] Results);

// The host owns all task transitions. File bytes never enter a clipboard store.
public sealed class BatchTransfers(Func<long>? time = null)
{
    private readonly Func<long> clock = time ?? (() => Environment.TickCount64);
    private sealed class TaskEntry(BatchSummary summary, string sender, string recipient)
    {
        public BatchSummary Summary = summary;
        public string Sender = sender, Recipient = recipient, State = "staging";
        public long Expires = Environment.TickCount64 + 600000;
        public long ExpiresAt = DateTimeOffset.UtcNow.AddMinutes(10).ToUnixTimeMilliseconds();
        public long Activity = Environment.TickCount64;
        public readonly Dictionary<int, BatchPage> Pages = [];
        public BatchItem[] Items = [];
        public readonly Dictionary<string, BatchResult> Results = [];
        public readonly Dictionary<string, CancellationTokenSource> Active = [];
        public Func<BatchItem, Stream>? Source;
        public Func<BatchItem, IFileDestination>? Destination;
        public BatchStatus Status => new(Summary, Sender, Recipient, ExpiresAt, State);
        public BatchInfo Info => new(Summary, Sender, Recipient, ExpiresAt, State, Results.Values.ToArray());
    }
    private readonly object gate = new();
    private readonly Dictionary<string, TaskEntry> tasks = [];
    private bool enabled;
    public event Action? Changed;
    public event Action<string>? Contact;
    public void Start() { lock (gate) enabled = true; }
    public void Stop() { lock (gate) { enabled = false; foreach (var t in tasks.Values) Stop(t, "cancelled"); } }
    public BatchStatus[] Snapshot() { lock (gate) { Sweep(); return tasks.Values.Where(t => t.State != "staging").Select(t => t.Status).ToArray(); } }
    public BatchItem[] Items(string id) { lock (gate) return tasks[id].Items; }
    public BatchResult[] Results(string id) { lock (gate) return tasks[id].Results.Values.ToArray(); }
    public void RevokeExcept(ISet<string> peers, string local)
    {
        lock (gate) foreach (var t in tasks.Values.Where(t => !peers.Contains(t.Sender == local ? t.Recipient : t.Sender))) Stop(t, "cancelled");
    }
    public void Sweep()
    {
        lock (gate) foreach (var t in tasks.Values)
        {
            var now = clock();
            if (t.State is "staging" or "pending" && now >= t.Expires) Stop(t, "expired");
            if (t.State == "accepted" && t.Active.Count == 0 && now - t.Activity >= (t.Results.Values.Any(r => r.State == "delivered") ? 86400000 : 60000)) Stop(t, "failed");
        }
    }
    private TaskEntry Find(string id)
    {
        Sweep(); Protocol.Require(enabled && Protocol.ValidId(id));
        return tasks.GetValueOrDefault(id) ?? throw new UnauthorizedAccessException();
    }
    public BatchJournal[] Export() { lock (gate) return tasks.Values.Where(t=>t.State!="staging").Select(t=>new BatchJournal(t.Info,t.Items)).ToArray(); }
    public void WithJournal(Action<BatchJournal[]> write) { lock(gate) write(Export()); }
    public void Restore(IEnumerable<BatchJournal> journal)
    {
        lock(gate) foreach(var row in journal)
        {
            BatchContract.Validate(row.Items);
            var task=new TaskEntry(row.Info.Task,row.Info.Sender,row.Info.Recipient) { Items=row.Items, State=BatchContract.Terminal(row.Info.State)?row.Info.State:"interrupted", ExpiresAt=row.Info.ExpiresAt };
            foreach(var (page,index) in row.Items.Chunk(128).Select((p,i)=>(p,i))) task.Pages[index]=new(row.Info.Task.Id,row.Info.Task.Digest,index,page);
            foreach(var result in row.Info.Results) task.Results[result.Id]=result.State is "pending" or "transferring" ? result with{State="failed",Error="进程中断，请重试失败项。"} : result;
            tasks[row.Info.Task.Id]=task;
        }
    }
    private void Signal() => Changed?.Invoke();
    private TaskEntry Create(BatchSummary summary, string sender, string recipient)
    {
        Protocol.Require(enabled && Protocol.ValidId(summary.Id) && Protocol.ValidHash(summary.Digest) && summary.Count is > 0 and <= BatchContract.MaxEntries);
        if (tasks.TryGetValue(summary.Id, out var old))
        {
            if (old.Sender != sender || old.Recipient != recipient) throw new UnauthorizedAccessException();
            Protocol.Require(Protocol.Encode(old.Summary) == Protocol.Encode(summary)); return old;
        }
        Sweep();
        Protocol.Require(tasks.Values.Count(t => !BatchContract.Terminal(t.State)) < 64);
        if (tasks.Count >= 256) tasks.Remove(tasks.First(x => BatchContract.Terminal(x.Value.State)).Key);
        var task = new TaskEntry(summary, sender, recipient) { Expires=clock()+600000,Activity=clock() }; tasks.Add(summary.Id, task); return task;
    }
    private void Commit(TaskEntry task)
    {
        if (task.State != "staging") return;
        var pages = task.Pages.OrderBy(x => x.Key).Select(x => x.Value).ToArray();
        task.Items = BatchContract.Assemble(task.Summary, pages);
        foreach (var item in task.Items) task.Results[item.Id] = new(item.Id);
        task.State = "pending"; Signal();
    }
    public BatchStatus Offer(string local, string peer, BatchSummary summary, BatchItem[] items, Func<BatchItem, Stream> source)
    {
        lock (gate)
        {
            foreach(var (page,index) in items.Chunk(128).Select((p,i)=>(p,i)))
                if(Protocol.Utf8(Protocol.Encode(new BatchPage(summary.Id,summary.Digest,index,page))).Length>262144) throw new IOException("清单单页过大，请减少选择数量或目录层级。");
            var task = Create(summary, local, peer);
            Protocol.Require(task.State == "staging");
            foreach (var (page, i) in items.Chunk(BatchContract.PageSize).Select((p, i) => (p, i))) task.Pages[i] = new(summary.Id, summary.Digest, i, page);
            Commit(task); task.Source = source; return task.Status;
        }
    }
    public void Accept(string id, Func<BatchItem, IFileDestination>? destination = null)
    {
        lock (gate)
        {
            var task = Find(id);
            Protocol.Require(task.State is "pending" or "accepted");
            if (task.State == "accepted") return;
            task.Destination = destination; task.State = "accepted"; task.Activity = clock(); Signal();
        }
    }
    public void LocalResult(string id, BatchResult result)
    {
        lock (gate) SetResult(Find(id), result);
    }
    private void SetResult(TaskEntry task, BatchResult result)
    {
        Protocol.Require(task.Results.ContainsKey(result.Id));
        var previous = task.Results[result.Id];
        if (previous.State == "saved") { Protocol.Require(result.State == "saved" && previous.Bytes == result.Bytes && previous.Hash == result.Hash); return; }
        Protocol.Require(task.State == "accepted" || task.State == "interrupted" && previous.State == "delivered" && result.State == "saved");
        task.Results[result.Id] = result;
        if(task.Results.Values.All(x=>x.State is "saved" or "failed")) task.State=BatchContract.Aggregate(task.Results.Values);
        task.Activity = clock(); Signal();
    }
    public void Decision(string id, string action)
    {
        lock (gate) Decide(Find(id), action);
    }
    private void Decide(TaskEntry task, string action)
    {
        if (BatchContract.Terminal(task.State)) return;
        if (action == "reject") { Protocol.Require(task.State == "pending"); Stop(task, "rejected"); }
        else if (action == "finish")
        {
            Protocol.Require(task.State == "accepted" && task.Results.Values.All(x => x.State is "saved" or "failed"));
            task.State = BatchContract.Aggregate(task.Results.Values); Signal();
        }
        else { Protocol.Require(action is "cancel" or "fail"); Stop(task, action == "cancel" ? "cancelled" : "failed"); }
    }
    private void Stop(TaskEntry task, string state)
    {
        if (BatchContract.Terminal(task.State)) return;
        task.State = state;
        foreach (var operation in task.Active.Values) operation.Cancel();
        Signal();
    }
    internal async Task Handle(HttpContext context, string action, string local, Func<string, SignedRequest, TrustedPeer> authenticate)
    {
        var binary = action is "upload" or "download";
        Protocol.Require(context.Request.Method == (action == "upload" ? "PUT" : action == "download" ? "GET" : "POST"));
        var feature = context.Features.Get<IHttpMaxRequestBodySizeFeature>();
        if (feature is not null) feature.MaxRequestBodySize = action == "upload" ? null : 1048576;
        using var reader = new StreamReader(context.Request.Body, new System.Text.UTF8Encoding(false,true));
        var signed = Protocol.Decode<SignedRequest>(binary ? System.Text.Encoding.UTF8.GetString(Convert.FromBase64String(context.Request.Headers["X-Clip-Proof"].ToString())) : await reader.ReadToEndAsync(context.RequestAborted));
        Protocol.Require(Protocol.Utf8(signed.Body).Length <= (action=="manifest-put" ? 262144 : 524288));
        var peer = authenticate("file-v2-" + action, signed).Hello;

        context.Response.Headers.CacheControl = "no-store";
        if (binary) { await Transfer(context, action, peer.DeviceId, Protocol.Decode<BatchRequest>(signed.Body)); return; }
        object response;
        lock (gate)
        {
            Protocol.Require(enabled);
            if (action == "capabilities") response = new { version = 2, receive = true, send = true, pageSize = BatchContract.PageSize, maxEntries = BatchContract.MaxEntries };
            else if (action == "list")
            {
                var capabilities = Protocol.Decode<BatchList>(signed.Body); Protocol.Require(capabilities.Receive && capabilities.Send); Contact?.Invoke(peer.DeviceId);
                response = Snapshot().Where(t => t.Sender == peer.DeviceId || t.Recipient == peer.DeviceId).ToArray();
            }
            else if (action == "offer")
            {
                Protocol.Require(peer.ListenPort == 0);
                response = Create(Protocol.Decode<BatchSummary>(signed.Body), peer.DeviceId, local).Status;
            }
            else if (action == "manifest-put")
            {
                var page = Protocol.Decode<BatchPage>(signed.Body); var task = Find(page.Id);
                if (task.Sender != peer.DeviceId) throw new UnauthorizedAccessException();
                Protocol.Require(page.Digest == task.Summary.Digest && page.Index >= 0 && page.Index < (task.Summary.Count + 127) / 128 && page.Items.Length == Math.Min(128,task.Summary.Count-page.Index*128));
                Protocol.Require(task.State == "staging" || task.Pages.ContainsKey(page.Index));
                if (task.Pages.TryGetValue(page.Index, out var old)) Protocol.Require(Protocol.Encode(old) == Protocol.Encode(page));
                else task.Pages.Add(page.Index, page);
                response = task.Status;
            }
            else
            {
                var request = Protocol.Decode<BatchRequest>(signed.Body); var task = Find(request.Id);
                // Idempotent receipts may be replayed after task completion.
                var auth = action == "saved" && task.Results.GetValueOrDefault(request.Entry ?? "")?.State is "saved" or "delivered" ? "read" : action;
                BatchContract.Authorize(task.Info, request.Key, peer.DeviceId, auth);
                if (action == "commit") { if (task.Sender != peer.DeviceId) throw new UnauthorizedAccessException(); Commit(task); response = task.Status; }
                else if (action is "manifest" or "details")
                {
                    Protocol.Require(task.State != "staging" && request.Index >= 0 && request.Index < task.Pages.Count);
                    response = action == "manifest" ? task.Pages[request.Index] : new BatchDetails(task.Status, task.Items.Skip(request.Index*128).Take(128).Select(x => task.Results[x.Id] with {SavedPath=null}).ToArray());
                }
                else
                {
                    if (action == "accept") { Protocol.Require(task.Sender == local); Accept(task.Summary.Id); }
                    else if (action == "saved")
                    {
                        if (task.Recipient != peer.DeviceId) throw new UnauthorizedAccessException();
                        var item = task.Items.Single(x => x.Id == request.Entry); var old = task.Results[item.Id];
                        Protocol.Require(item.Kind == "directory" ? request.Bytes == 0 && request.Hash is null : old.State is "delivered" or "saved" && old.Bytes == request.Bytes && old.Hash == request.Hash);
                        SetResult(task, new(item.Id,"saved",request.Bytes,Hash:request.Hash));
                    }
                    else if (action == "entry-fail") SetResult(task, new(request.Entry!, "failed", Error: request.Error?.Length > 256 ? request.Error[..256] : request.Error));
                    else Decide(task, action);
                    response = task.Status;
                }
            }
        }
        context.Response.ContentType = "application/json";
        await context.Response.WriteAsync(Protocol.Encode(response), context.RequestAborted);
    }
    private async Task Transfer(HttpContext context, string action, string peer, BatchRequest request)
    {
        TaskEntry task; BatchItem item; CancellationTokenSource cancellation;
        lock (gate)
        {
            task = Find(request.Id);
            if(action=="upload" && task.Results.GetValueOrDefault(request.Entry??"")?.State=="saved")
            {
                BatchContract.Authorize(task.Info,request.Key,peer,"read");
                if(peer!=task.Sender) throw new UnauthorizedAccessException();
                context.Response.StatusCode=204; return;
            }
            BatchContract.Authorize(task.Info, request.Key, peer, action);
            item = task.Items.Single(x => x.Id == request.Entry);
            Protocol.Require(item.Kind == "file");
            if (action == "upload" && task.Results[item.Id].State == "saved") { context.Response.StatusCode = 204; return; }
            Protocol.Require(task.Results[item.Id].State == "pending" && task.Active.Count < 2 && (action == "download" ? task.Source is not null : task.Destination is not null));
            cancellation = CancellationTokenSource.CreateLinkedTokenSource(context.RequestAborted);
            task.Active.Add(item.Id, cancellation); task.Results[item.Id] = new(item.Id,"transferring");
        }
        try
        {
            if (action == "download")
            {
                using var source = task.Source!(item);
                context.Response.ContentType = "application/octet-stream";
                context.Response.ContentLength = item.Size;
                var result = await Copy(source,context.Response.Body,item.Size,cancellation,bytes => Progress(task,item,bytes));
                lock (gate) { cancellation.Token.ThrowIfCancellationRequested(); SetResult(task,new(item.Id,"delivered",result.Bytes,Hash:result.Hash)); }
            }
            else
            {
                using var destination = task.Destination!(item);
                var result = await Copy(context.Request.Body,destination.Stream,item.Size,cancellation,bytes => Progress(task,item,bytes));
                lock (gate)
                {
                    cancellation.Token.ThrowIfCancellationRequested();
                    destination.Commit(); SetResult(task,new(item.Id,"saved",result.Bytes,Hash:result.Hash));
                }
                context.Response.StatusCode = 204;
            }
        }
        catch (Exception)
        {
            lock (gate) if (task.State == "accepted") SetResult(task,new(item.Id,"failed",Error:"文件读取、连接或保存失败，请检查来源及目标后重试。"));
            throw;
        }
        finally { lock (gate) { task.Active.Remove(item.Id); cancellation.Dispose(); } }
    }
    private void Progress(TaskEntry task, BatchItem item, long bytes)
    {
        lock (gate) { task.Activity = clock(); task.Results[item.Id] = task.Results[item.Id] with { Bytes = bytes }; }
    }
    public static async Task<(long Bytes, string Hash)> Copy(Stream source, Stream target, long? size, CancellationTokenSource cancellation, Action<long> progress)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var buffer = new byte[65536]; long total = 0;
        while (true)
        {
            cancellation.CancelAfter(TimeSpan.FromSeconds(60));
            var read = await source.ReadAsync(buffer,cancellation.Token); if (read == 0) break;
            Protocol.Require(total <= long.MaxValue-read); total += read;
            Protocol.Require(size is null || total <= size);
            hash.AppendData(buffer,0,read); await target.WriteAsync(buffer.AsMemory(0,read),cancellation.Token); progress(total);
        }
        Protocol.Require(size is null || total == size);
        await target.FlushAsync(cancellation.Token);
        return (total,Convert.ToHexString(hash.GetHashAndReset()).ToLowerInvariant());
    }
}
