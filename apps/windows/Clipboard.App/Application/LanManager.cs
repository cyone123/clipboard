using Clip.Lan;

namespace Clip;

internal sealed class LanManager : IAsyncDisposable
{
    private readonly HistoryService service;
    internal DeviceIdentity Identity { get; }
    internal SyncEndpoint Endpoint { get; }
    private LanHttpsHost? host;
    private readonly WindowsDnsSd discovery = new();
    private CancellationTokenSource? lifetime;
    private Task? worker;
    internal bool Enabled => lifetime is not null;
    internal string Status { get; private set; } = "LAN 已关闭";
    internal event Action? Changed;
    internal WindowsDnsSd.Found[] Found => discovery.Results;
    internal bool SendRealtime => service.Repository.GetSetting("lan.send") == "true";
    internal bool ReceiveRealtime => service.Repository.GetSetting("lan.receive") == "true";
    internal Func<Change, Func<bool>, Task>? WriteRequested { get; set; }
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, (string? Local, string? Remote)> realtimePeers = new();
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, (int Count, long Next)> retries = new();
    private bool wasPaused;
    internal int Port => int.TryParse(service.Repository.GetSetting("lan.port"), out var value) ? Math.Clamp(value, 1024, 65535) : Protocol.Port;
    internal LanManager(HistoryService service)
    {
        this.service = service;
        Identity = DeviceIdentity.LoadWindows(HistoryRepository.DataDirectory);
        Endpoint = new(Identity, service.Repository, Path.Combine(HistoryRepository.DataDirectory, "lan-incoming"), service.InstallLanAsync); Endpoint.Changed += Notify; discovery.Changed += Notify;
        service.ExternalCaptured += content => { if (Enabled && SendRealtime && !service.Paused && service.Repository.ActiveLanAsset(content) is { } asset) Endpoint.Realtime.Local(Identity.Hello.DeviceId, asset); };
        Endpoint.Realtime.Accepted += message => { if (message.OriginDeviceId != Identity.Hello.DeviceId) _ = ReceiveLive(message); };
        service.Changed += () => { if (service.Paused != wasPaused) { wasPaused = service.Paused; Endpoint.Realtime.Clear(); realtimePeers.Clear(); } };
        if (service.Repository.GetSetting("lan.running") == "true") _ = Enable();
    }
    private void Notify() => Changed?.Invoke();
    internal async Task Enable(int? port = null)
    {
        if (Enabled) return;
        var selected = port ?? Port; Protocol.Require(selected is >= 1024 and <= 65535);
        service.Repository.SetSetting("lan.port", selected.ToString());
        await service.MutateAsync(r => r.EnableLan(Identity.Hello.DeviceId));
        try
        {
            host = await LanHttpsHost.Start(Identity, async (action, body, token) =>
            {
                var response = await Endpoint.Dispatch(action, body, token);
                if (action == "exchange") await service.MutateAsync(_ => { });
                return response;
            }, selected);
            discovery.Start(Identity.Hello.DeviceId, selected);
            lifetime = new(); service.Repository.SetSetting("lan.running", "true");
            worker = Run(lifetime.Token); Status = "LAN 已开启 · 等待可信设备"; Notify();
        }
        catch { if (host is not null) await host.DisposeAsync(); host = null; Status = "LAN 启动失败：检查端口占用或网络权限"; Notify(); throw; }
    }
    internal void Discover() => discovery.Browse();
    internal void SetRealtime(bool send, bool receive)
    { service.Repository.SetSetting("lan.send", send.ToString().ToLowerInvariant()); service.Repository.SetSetting("lan.receive", receive.ToString().ToLowerInvariant()); Endpoint.Realtime.Clear(); realtimePeers.Clear(); Notify(); }
    internal void Retry() { retries.Clear(); realtimePeers.Clear(); Endpoint.RetryContent(); Notify(); }
    private async Task ReceiveLive(RealtimeMessage message)
    {
        bool Current() => Enabled && ReceiveRealtime && !service.Paused && Endpoint.Realtime.Current(message.MessageId);
        if (!Current() || WriteRequested is null) return;
        try { await WriteRequested(message.Asset, Current); }
        catch { Status = "实时剪贴板未能写回，可从历史手动复制"; Notify(); }
    }
    private async Task Run(CancellationToken token)
    {
        var states = new System.Collections.Concurrent.ConcurrentDictionary<string, Dictionary<string, long>>();
        while (!token.IsCancellationRequested)
        {
            await Task.WhenAll(service.Repository.Peers().Where(p => p.Address is not null).Take(16).Select(async peer =>
            {
                var retry = retries.GetValueOrDefault(peer.Hello.DeviceId);
                if (retry.Next > Environment.TickCount64) return;
                try
                {
                    using var connection = new SyncConnection(Identity, peer);
                    states[peer.Hello.DeviceId] = await connection.Exchange(service.Repository, states.GetValueOrDefault(peer.Hello.DeviceId) ?? [], true, token);
                    foreach (var asset in service.Repository.MissingPayloads())
                    {
                        var transfer = new BlobTransfer(Path.Combine(HistoryRepository.DataDirectory, "lan-downloads"));
                        var offset = transfer.Offset(asset);
                        while (offset < asset.ByteSize)
                        {
                            var bytes = await connection.ReadRange(asset.PayloadHash!, offset, (int)Math.Min(Protocol.ChunkSize, asset.ByteSize - offset), token);
                            if (bytes is null) break;
                            var complete = await transfer.Append(asset, offset, bytes, path => service.InstallLanAsync(asset, path, token), token); offset += bytes.Length;
                            if (complete) await connection.Call("payload-ack", Protocol.Encode(asset.PayloadHash!), token);
                        }
                    }
                    await service.MutateAsync(_ => { }); Status = "LAN 已连接 · 历史已交换";
                    var baseline = !realtimePeers.TryGetValue(peer.Hello.DeviceId, out var seen);
                    var localId = Endpoint.Realtime.LatestId;
                    var outbound = baseline || service.Paused ? null : Endpoint.Realtime.Export(seen.Local);
                    var result = Protocol.Decode<RealtimeResult>(await connection.Call("realtime", Protocol.Encode(new RealtimeRequest(baseline, seen.Remote, outbound)), token));
                    realtimePeers[peer.Hello.DeviceId] = (localId, result.Latest);
                    if (!baseline && result.Message is not null && !service.Paused) Endpoint.Realtime.Receive(result.Message);
                    retries.TryRemove(peer.Hello.DeviceId, out _);
                }
                catch (OperationCanceledException) when (token.IsCancellationRequested) { return; }
                catch (Exception error) {
                    realtimePeers.TryRemove(peer.Hello.DeviceId, out _);
                    var permanent = error is HttpRequestException { StatusCode: System.Net.HttpStatusCode.Forbidden or System.Net.HttpStatusCode.BadRequest } || error is System.Security.Authentication.AuthenticationException;
                    retries[peer.Hello.DeviceId] = (retry.Count + 1, permanent ? long.MaxValue : Environment.TickCount64 + (long)RetrySchedule.Delay(retry.Count + 1, Random.Shared.NextDouble()).TotalMilliseconds);
                    Status = permanent ? "设备认证或协议失败，请检查配对并手动重试" : "LAN 暂未连接，已有历史保留；将退避重试";
                }
            }));
            Notify();
            try { await Task.Delay(service.Repository.Peers().Any(p => p.Address is not null) ? 500 : 30000, token); } catch (OperationCanceledException) { return; }
        }
    }
    internal async Task Disable()
    {
        var old = lifetime; lifetime = null; old?.Cancel(); Endpoint.CancelPairing();
        realtimePeers.Clear(); retries.Clear(); Endpoint.Realtime.Clear();
        if (worker is not null) await worker; worker = null; old?.Dispose();
        if (host is not null) await host.DisposeAsync(); host = null;
        discovery.Dispose();
        service.Repository.SetSetting("lan.running", "false"); Status = "LAN 已暂停，恢复后补齐历史"; Notify();
    }
    internal void Revoke(string id) { service.Repository.RemovePeer(id); Notify(); }
    public async ValueTask DisposeAsync() { await Disable(); discovery.Dispose(); Identity.Dispose(); }
}
