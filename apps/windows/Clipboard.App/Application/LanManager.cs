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
    internal int Port => int.TryParse(service.Repository.GetSetting("lan.port"), out var value) ? Math.Clamp(value, 1024, 65535) : Protocol.Port;
    internal LanManager(HistoryService service)
    {
        this.service = service;
        Identity = DeviceIdentity.LoadWindows(HistoryRepository.DataDirectory);
        Endpoint = new(Identity, service.Repository, Path.Combine(HistoryRepository.DataDirectory, "lan-incoming"), service.InstallLanAsync); Endpoint.Changed += Notify; discovery.Changed += Notify;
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
    private async Task Run(CancellationToken token)
    {
        var states = new Dictionary<string, Dictionary<string, long>>();
        while (!token.IsCancellationRequested)
        {
            foreach (var peer in service.Repository.Peers().Where(p => p.Address is not null))
            {
                try
                {
                    using var connection = new SyncConnection(Identity, peer);
                    states[peer.Hello.DeviceId] = await connection.Exchange(service.Repository, states.GetValueOrDefault(peer.Hello.DeviceId) ?? [], false, token);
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
                }
                catch (OperationCanceledException) when (token.IsCancellationRequested) { return; }
                catch { Status = "LAN 暂未连接，已有历史保留；可手动重试"; }
            }
            Notify();
            try { await Task.Delay(1500, token); } catch (OperationCanceledException) { return; }
        }
    }
    internal async Task Disable()
    {
        var old = lifetime; lifetime = null; old?.Cancel(); Endpoint.CancelPairing();
        if (worker is not null) await worker; worker = null; old?.Dispose();
        if (host is not null) await host.DisposeAsync(); host = null;
        discovery.Dispose();
        service.Repository.SetSetting("lan.running", "false"); Status = "LAN 已暂停，恢复后补齐历史"; Notify();
    }
    internal void Revoke(string id) { service.Repository.RemovePeer(id); Notify(); }
    public async ValueTask DisposeAsync() { await Disable(); discovery.Dispose(); Identity.Dispose(); }
}
