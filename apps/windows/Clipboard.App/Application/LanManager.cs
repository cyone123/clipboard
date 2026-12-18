using Clip.Lan;

namespace Clip;

internal sealed partial class LanManager : IAsyncDisposable
{
    private readonly HistoryService service;
    private readonly string dataDirectory;
    private readonly bool isolated;
    internal DeviceIdentity Identity { get; }
    internal SyncEndpoint Endpoint { get; }
    internal LanFileTransferManager Files { get; }
    private LanHttpsHost? host;
    private WindowsDnsSd discovery = new();
    private CancellationTokenSource? lifetime;
    private Task? worker;
    private Task? fileWorker;
    private readonly SemaphoreSlim wake = new(0, 1);
    private readonly SemaphoreSlim lifecycle = new(1, 1);
    internal bool Enabled => remote?.State.Lan?.Enabled ?? (lifetime is not null);
    private string status = "LAN 已关闭";
    internal string Status { get => remote?.State.Lan?.Status ?? status; private set => status=value; }
    private string? problem;
    internal string? Problem { get => remote is null ? problem : remote.State.Lan?.Problem; private set => problem=value; }
    internal event Action? Changed;
    internal Func<Task>? SelectLanRequested { get; set; }
    internal Func<Task>? SelectOffRequested { get; set; }
    internal WindowsDnsSd.Found[] Found => remote?.State.Lan?.Found ?? discovery.Results;
    internal bool ReceiveRealtime => remote?.State.Lan?.ReceiveRealtime ?? (service.Repository.GetSetting("lan.receive") == "true");
    internal string DiagnosticsJson() => Protocol.Encode(new { protocolVersion = 1, enabled = Enabled, trustedPeers = service.Repository.Peers().Count, updateLocalClipboard = ReceiveRealtime, pendingPayloads = service.Repository.MissingPayloads().Count, deviceValidation = "pending" });
    internal Func<Change, Func<bool>, Task>? WriteRequested { get; set; }
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, (string? Local, string? Remote)> realtimePeers = new();
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, (int Count, long Next)> retries = new();
    private bool wasPaused;
    private bool contentFailed;
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, long> successfulConnections = new();
    internal bool HasConnectionErrors => remote?.State.Lan?.ConnectionErrors ?? !retries.IsEmpty;
    internal string? ConnectionProblem => remote is not null ? remote.State.Lan?.ConnectionProblem : retries.IsEmpty ? null : retries.Values.Any(r => r.Next == long.MaxValue)
        ? "设备认证或协议失败。请检查配对，再重新连接；必要时移除设备并重新配对。"
        : "设备暂时无法连接，正在自动重试。请检查对方是否在线及防火墙设置。";
    internal bool HasContentErrors => remote?.State.Lan?.ContentErrors ?? (contentFailed || Endpoint.HasContentFailures);
    internal bool IsConnected(string id) => remote is not null ? remote.State.Lan!.Connected.Contains(id) : Enabled && (Endpoint.RecentlyConnected(id) || successfulConnections.TryGetValue(id, out var at) && Environment.TickCount64 - at < 45000);
    internal int Port => remote is not null ? remote.State.Lan!.Port : int.TryParse(service.Repository.GetSetting("lan.port"), out var value) ? Math.Clamp(value, 1024, 65535) : Protocol.Port;
    internal LanManager(HistoryService service,string? directory=null,bool isolated=false)
    {
        this.service = service;
        dataDirectory=directory??HistoryRepository.DataDirectory; this.isolated=isolated;
        Identity = DeviceIdentity.LoadWindows(dataDirectory);
        Endpoint = new(Identity, service.Repository, Path.Combine(dataDirectory, "lan-incoming"), service.InstallLanAsync);
        Files = new(Identity, service.Repository, () => discovery.Results, Endpoint.RecentlyConnected);
        Endpoint.Changed += () => { try { if (wake.CurrentCount == 0) wake.Release(); } catch (SemaphoreFullException) { } Notify(); };
        discovery.Changed += Notify;
        service.ExternalCaptured += content => { if (Enabled && !service.Paused && service.Repository.ActiveLanAsset(content) is { } asset) Endpoint.Realtime.Local(Identity.Hello.DeviceId, asset); };
        Endpoint.Realtime.Accepted += message => { if (message.OriginDeviceId != Identity.Hello.DeviceId) _ = ReceiveLive(message); };
        service.Changed += () => { if (service.Paused != wasPaused) { wasPaused = service.Paused; Endpoint.Realtime.Clear(); realtimePeers.Clear(); } };
        var selected=service.Repository.GetSetting("sync.channel");
        if (selected=="Lan" || selected is null && service.Repository.GetSetting("lan.running")=="true") _ = Enable();
    }
    private void Notify() => Changed?.Invoke();
    internal async Task Enable(int? port = null)
    {
        if(remote is not null) { await remote.CallAsync<bool>("lan.enable",port); return; }
        if (SelectLanRequested is not null) { if(port is not null) service.Repository.SetSetting("lan.port",port.Value.ToString()); await SelectLanRequested(); return; }
        await EnableDirect(port);
    }
    internal async Task EnableDirect(int? port = null)
    {
        await lifecycle.WaitAsync(); try { await EnableCore(port); } finally { lifecycle.Release(); }
    }
    private async Task EnableCore(int? port = null)
    {
        if (Enabled) return;
        Problem = null;
        var selected = port ?? Port; Protocol.Require(selected is >= 1024 and <= 65535);
        service.Repository.SetSetting("lan.port", selected.ToString());
        Identity.SetListenPort(selected);
        await service.MutateAsync(r => r.EnableLan(Identity.Hello.DeviceId));
        try
        {
            host = await LanHttpsHost.Start(Identity, async (action, body, token) =>
            {
                var response = await Endpoint.Dispatch(action, body, token);
                if (action == "exchange") await service.MutateAsync(_ => { });
                return response;
            }, isolated?0:selected,isolated, Files.Server, Endpoint.Authenticate, Files.Batch.Server);
            if(isolated) Identity.SetListenPort(host.Address.Port);
            discovery.Changed -= Notify; discovery.Dispose(); discovery = new(); discovery.Changed += Notify;
            try { if(!isolated) { discovery.Start(Identity.Hello.DeviceId, selected); discovery.Browse(); } }
            catch { Problem = "设备发现暂不可用，可手动填写地址连接"; }
            lifetime = new(); service.Repository.SetSetting("lan.running", "true");
            Files.Server.Start(); Files.Batch.Server.Start(); fileWorker = Task.WhenAll(Files.Run(lifetime.Token),Files.Batch.Run(lifetime.Token));
            worker = Run(lifetime.Token); Status = "LAN 已开启 · 等待可信设备"; Notify();
        }
        catch { if (host is not null) await host.DisposeAsync(); host = null; Problem = Status = "LAN 启动失败：检查端口占用或网络权限"; Notify(); throw; }
    }
    internal void Discover() { if(remote is not null) remote.Call<bool>("lan.discover"); else discovery.Browse(); }
    internal void SetRealtime(bool updateLocal)
    {
        if(remote is not null) { remote.Call<bool>("lan.realtime",updateLocal); return; } service.Repository.SetSetting("lan.receive", updateLocal.ToString().ToLowerInvariant()); Endpoint.Realtime.Clear(); realtimePeers.Clear(); Notify(); }
    internal void Retry() { if(remote is not null) { remote.Call<bool>("lan.retry"); return; } retries.Clear(); realtimePeers.Clear(); try { if (wake.CurrentCount == 0) wake.Release(); } catch (SemaphoreFullException) { } Notify(); }
    internal void RetryIncompleteSync() { if(remote is not null) { remote.Call<bool>("lan.content"); return; } contentFailed = false; Problem = null; Endpoint.RetryContent(); try { if (wake.CurrentCount == 0) wake.Release(); } catch (SemaphoreFullException) { } Notify(); }
    private async Task ReceiveLive(RealtimeMessage message)
    {
        bool Current() => Enabled && ReceiveRealtime && !service.Paused && Endpoint.Realtime.Current(message.MessageId);
        if (!Current() || WriteRequested is null) return;
        try { await WriteRequested(message.Asset, Current); }
        catch { Problem = "实时剪贴板未能写回，可从历史手动复制"; Notify(); }
    }
    private async Task Run(CancellationToken token)
    {
        var states = new System.Collections.Concurrent.ConcurrentDictionary<string, Dictionary<string, long>>();
        while (!token.IsCancellationRequested)
        {
            await Task.WhenAll(service.Repository.Peers().Where(p => p.Address is not null && (p.Hello.ListenPort == 0 || string.CompareOrdinal(Identity.Hello.DeviceId, p.Hello.DeviceId) < 0)).Take(16).Select(async peer =>
            {
                var retry = retries.GetValueOrDefault(peer.Hello.DeviceId);
                if (retry.Next > Environment.TickCount64) return;
                try
                {
                    using var connection = new SyncConnection(Identity, peer);
                    states[peer.Hello.DeviceId] = await connection.Exchange(service.Repository, states.GetValueOrDefault(peer.Hello.DeviceId) ?? [], true, token);
                    foreach (var asset in service.Repository.MissingPayloads())
                    {
                        try {
                        if (asset.ContentId.StartsWith("image:") && service.Repository.ReadPayload(asset.PayloadHash!, 0, 1) is not null)
                        { await service.InstallLanAsync(asset, service.Images.OriginalPath(asset.PayloadHash!), token); await connection.Call("payload-ack", Protocol.Encode(asset.PayloadHash!), token); continue; }
                        var transfer = new BlobTransfer(Path.Combine(dataDirectory, "lan-downloads"));
                        var offset = transfer.Offset(asset);
                        while (offset < asset.ByteSize)
                        {
                            var bytes = await connection.ReadRange(asset.PayloadHash!, offset, (int)Math.Min(Protocol.ChunkSize, asset.ByteSize - offset), token);
                            if (bytes is null) { contentFailed = true; Problem = "对端已无可读取原件，部分历史尚未完成同步"; break; }
                            var complete = await transfer.Append(asset, offset, bytes, path => service.InstallLanAsync(asset, path, token), token); offset += bytes.Length;
                            if (complete) await connection.Call("payload-ack", Protocol.Encode(asset.PayloadHash!), token);
                        }
                        } catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
                        catch { contentFailed = true; Problem = "部分内容同步失败，文本与其他历史将继续；可手动重试"; }
                    }
                    if (contentFailed && service.Repository.MissingPayloads().Count == 0)
                    { contentFailed = false; Problem = null; }
                    await service.MutateAsync(_ => { }); Status = "LAN 已连接 · 历史已交换";
                    var baseline = !realtimePeers.TryGetValue(peer.Hello.DeviceId, out var seen);
                    var localId = Endpoint.Realtime.LatestId;
                    var outbound = baseline || service.Paused ? null : Endpoint.Realtime.Export(seen.Local);
                    var result = Protocol.Decode<RealtimeResult>(await connection.Call("realtime", Protocol.Encode(new RealtimeRequest(baseline, seen.Remote, outbound)), token));
                    realtimePeers[peer.Hello.DeviceId] = (localId, result.Latest);
                    if (!baseline && result.Message is not null && !service.Paused) Endpoint.Realtime.Receive(result.Message);
                    retries.TryRemove(peer.Hello.DeviceId, out _);
                    successfulConnections[peer.Hello.DeviceId] = Environment.TickCount64;
                }
                catch (OperationCanceledException) when (token.IsCancellationRequested) { return; }
                catch (Exception error) {
                    successfulConnections.TryRemove(peer.Hello.DeviceId, out _);
                    realtimePeers.TryRemove(peer.Hello.DeviceId, out _);
                    var permanent = error is HttpRequestException { StatusCode: System.Net.HttpStatusCode.Forbidden or System.Net.HttpStatusCode.BadRequest } || error is System.Security.Authentication.AuthenticationException || error.InnerException is System.Security.Authentication.AuthenticationException;
                    retries[peer.Hello.DeviceId] = (retry.Count + 1, permanent ? long.MaxValue : Environment.TickCount64 + (long)RetrySchedule.Delay(retry.Count + 1, Random.Shared.NextDouble()).TotalMilliseconds);
                    Status = permanent ? "设备认证或协议失败，请检查配对并手动重试" : "LAN 暂未连接，已有历史保留；将退避重试";
                    if (!permanent) foreach (var candidate in discovery.Results.Where(f => f.Name.StartsWith("Clip-" + peer.Hello.DeviceId[..8], StringComparison.OrdinalIgnoreCase) && f.Address != peer.Address))
                    {
                        try
                        {
                            using var probe = new LanHttpsClient(new Uri(candidate.Address), peer.Hello.PublicKey);
                            var hello = Protocol.Decode<PeerHello>(await probe.Call("hello", "{}", token));
                            if (hello.DeviceId == peer.Hello.DeviceId && hello.PublicKey == peer.Hello.PublicKey) { service.Repository.SavePeer(peer with { Address = candidate.Address }); retries.TryRemove(peer.Hello.DeviceId, out _); break; }
                        }
                        catch (OperationCanceledException) when (token.IsCancellationRequested) { return; }
                        catch { }
                    }
                }
            }));
            Notify();
            try { await wake.WaitAsync(service.Repository.Peers().Any(p => p.Address is not null) ? 500 : 30000, token); } catch (OperationCanceledException) { return; }
        }
    }
    internal async Task Disable(bool persist = true)
    {
        if(remote is not null) { await remote.CallAsync<bool>("lan.disable"); return; }
        if(persist && SelectOffRequested is not null) { await SelectOffRequested(); return; }
        await DisableDirect(persist);
    }
    internal async Task DisableDirect(bool persist = true)
    {
        await lifecycle.WaitAsync(); try { await DisableCore(persist); } finally { lifecycle.Release(); }
    }
    private async Task DisableCore(bool persist = true)
    {
        var old = lifetime; lifetime = null; old?.Cancel(); Endpoint.CancelPairing();
        Files.Server.Stop(); Files.Batch.Server.Stop();
        realtimePeers.Clear(); retries.Clear(); successfulConnections.Clear(); Endpoint.ForgetConnections(); Endpoint.Realtime.Clear();
        if (worker is not null) await worker; worker = null;
        if (fileWorker is not null) await fileWorker; fileWorker = null; old?.Dispose();
        if (host is not null) await host.DisposeAsync(); host = null;
        successfulConnections.Clear(); Endpoint.ForgetConnections();
        discovery.Dispose();
        if (persist) service.Repository.SetSetting("lan.running", "false"); Status = "LAN 已关闭，开启后补齐历史"; Notify();
    }
    internal async Task Revoke(string id)
    {
        if(remote is not null) { await remote.CallAsync<bool>("lan.revoke",id); return; }
        await lifecycle.WaitAsync();
        try { var restart = Enabled; if (restart) await DisableCore(false); service.Repository.RemovePeer(id); if (restart) await EnableCore(); Notify(); }
        finally { lifecycle.Release(); }
    }
    public async ValueTask DisposeAsync() { await Disable(false); discovery.Dispose(); Identity.Dispose(); }
}
