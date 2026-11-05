using Clip.Lan;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace Clip;

internal sealed class LanSettingsControl : UserControl, IDisposable
{
    private readonly HistoryService history;
    private readonly LanManager lan;
    private readonly StackPanel panel = new() { Spacing = 12 };
    private readonly TextBlock status = new() { TextWrapping = TextWrapping.Wrap };
    private readonly TextBlock scale = new() { TextWrapping = TextWrapping.Wrap, FontSize = 12 };
    private readonly TextBlock pair = new() { TextWrapping = TextWrapping.Wrap, FontSize = 24 };
    private readonly TextBox address = new() { Header = "另一台 Windows 的 HTTPS 地址", PlaceholderText = "https://192.168.1.10:47381/" };
    private readonly NumberBox port = new() { Header = "本机监听端口", Minimum = 1024, Maximum = 65535, Value = Protocol.Port };
    private readonly StackPanel devices = new() { Spacing = 8 };
    private readonly StackPanel discovered = new() { Spacing = 8 };
    private readonly Microsoft.UI.Dispatching.DispatcherQueueTimer timer;
    private PairingClient? client;
    private readonly CancellationTokenSource lifetime = new();
    private bool disposed;
    private string? uiProblem;
    private string deviceKey = "", foundKey = "";
    internal LanSettingsControl(HistoryService history, LanManager lan)
    {
        this.history = history; this.lan = lan; port.Value = lan.Port;
        panel.Children.Add(new TextBlock { Text = "局域网同步", FontWeight = Microsoft.UI.Text.FontWeights.SemiBold });
        panel.Children.Add(status); panel.Children.Add(scale);
        panel.Children.Add(new TextBlock { Text = "开启后，将当前保留历史和收藏同步给已配对设备。Windows 会汇集中继各设备的历史；队列保持本机独立。", TextWrapping = TextWrapping.Wrap, FontSize = 12 });
        panel.Children.Add(port);
        Button("开启并同步现有历史", async () => { await lan.Enable((int)port.Value); lan.Retry(); });
        Button("暂停 LAN", () => lan.Disable());
        Button("立即重试", () => { lan.Retry(); return Task.CompletedTask; });
        var send = new ToggleSwitch { Header = "发送新复制到其他设备", IsOn = lan.SendRealtime, OffContent = "关闭", OnContent = "开启" };
        var receive = new ToggleSwitch { Header = "接收并写入本机剪贴板", IsOn = lan.ReceiveRealtime, OffContent = "关闭", OnContent = "开启" };
        send.Toggled += (_, _) => lan.SetRealtime(send.IsOn, receive.IsOn); receive.Toggled += (_, _) => lan.SetRealtime(send.IsOn, receive.IsOn);
        panel.Children.Add(send); panel.Children.Add(receive);
        panel.Children.Add(new TextBlock { Text = "实时同步默认关闭，不会自动粘贴或加入队列。暂停捕获同时暂停实时收发；历史继续补齐。", FontSize = 12, TextWrapping = TextWrapping.Wrap });
        Button("允许新设备配对（120 秒）", () => { if (!lan.Enabled) throw new InvalidOperationException(); lan.Endpoint.OpenPairing(); return Task.CompletedTask; });
        panel.Children.Add(pair);
        Button("两端短码一致，确认配对", Confirm);
        Button("取消配对", () => { client?.Dispose(); client = null; lan.Endpoint.CancelPairing(); return Task.CompletedTask; });
        Button("发现 Windows 设备", () => { lan.Discover(); return Task.CompletedTask; });
        panel.Children.Add(discovered); panel.Children.Add(address);
        Button("连接并核对短码", async () =>
        {
            if (!lan.Enabled) throw new InvalidOperationException();
            client?.Dispose(); client = new PairingClient(lan.Identity, address.Text.Trim()); await client.Start(lifetime.Token);
        });
        panel.Children.Add(new TextBlock { Text = "已配对设备", FontWeight = Microsoft.UI.Text.FontWeights.SemiBold }); panel.Children.Add(devices);
        panel.Children.Add(new TextBlock { Text = "防火墙仅允许专用网络的本机监听端口。发现不可用时，可手动输入本机局域网地址；不要开放公网端口。", FontSize = 12, TextWrapping = TextWrapping.Wrap });
        Content = panel; lan.Changed += OnChanged;
        timer = DispatcherQueue.CreateTimer(); timer.Interval = TimeSpan.FromSeconds(1); timer.Tick += (_, _) => Refresh();
        Loaded += async (_, _) => { timer.Start(); var stats = await Task.Run(history.Repository.Statistics); if (!disposed) scale.Text = $"当前历史 {stats.Total:N0} 条（收藏 {stats.Favorites:N0}）· 图片 {stats.ImageBytes / 1048576d:0.#} MiB\n本机地址：{Addresses()}"; Refresh(); };
    }
    private static string Addresses() => string.Join("、", System.Net.NetworkInformation.NetworkInterface.GetAllNetworkInterfaces()
        .Where(n => n.OperationalStatus == System.Net.NetworkInformation.OperationalStatus.Up).SelectMany(n => n.GetIPProperties().UnicastAddresses)
        .Where(a => a.Address.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork && !System.Net.IPAddress.IsLoopback(a.Address) && LanHttpsHost.LocalAddress(a.Address)).Select(a => a.Address.ToString()));
    private void Button(string label, Func<Task> action)
    {
        var button = new Button { Content = label, HorizontalAlignment = HorizontalAlignment.Stretch };
        button.Click += async (_, _) =>
        {
            if (disposed) return; button.IsEnabled = false; uiProblem = null;
            try { await action(); }
            catch (OperationCanceledException) { }
            catch { uiProblem = "操作未完成，请检查 LAN 状态、地址及配对窗口后重试"; }
            finally { button.IsEnabled = !disposed; Refresh(); }
        };
        panel.Children.Add(button);
    }
    private async Task Confirm()
    {
        if (client is null) { lan.Endpoint.ConfirmPairing(lan.Endpoint.PairCode ?? throw new InvalidOperationException()); return; }
        var candidate = client; var complete = await candidate.Confirm(lifetime.Token);
        while (!complete && client == candidate && !lifetime.IsCancellationRequested) { await Task.Delay(1000, lifetime.Token); complete = await candidate.Status(lifetime.Token); }
        if (complete && !disposed) { history.Repository.SavePeer(new(candidate.Server!, candidate.Address)); candidate.Dispose(); client = null; lan.Retry(); }
    }
    private void OnChanged() => DispatcherQueue.TryEnqueue(Refresh);
    private void Refresh()
    {
        if (disposed) return; status.Text = lan.Status + (lan.Problem is null ? "" : "\n" + lan.Problem) + (uiProblem is null ? "" : "\n" + uiProblem); port.IsEnabled = !lan.Enabled;
        try { pair.Text = client is not null ? $"核对短码：{client.Code}" : lan.Endpoint.PairCode is { } code ? $"{lan.Endpoint.PairName} · {code}" : "双方打开配对窗口后核对同一短码"; } catch { client?.Dispose(); client = null; pair.Text = "配对已过期，请重新开始"; }
        var peers = history.Repository.Peers(); var key = string.Join("|", peers.Select(p => p.Hello.DeviceId));
        if (key != deviceKey) { deviceKey = key; devices.Children.Clear(); foreach (var peer in peers) { var button = new Button { Content = $"移除设备：{peer.Hello.Name}", HorizontalAlignment = HorizontalAlignment.Stretch }; button.Click += async (_, _) => { try { await lan.Revoke(peer.Hello.DeviceId); } catch { uiProblem = "设备移除未完成，请重试"; } }; devices.Children.Add(button); } }
        var found = lan.Found; key = string.Join("|", found.Select(f => f.Address));
        if (key != foundKey) { foundKey = key; discovered.Children.Clear(); foreach (var result in found) { var button = new Button { Content = result.Name, HorizontalAlignment = HorizontalAlignment.Stretch }; button.Click += (_, _) => address.Text = result.Address; discovered.Children.Add(button); } }
    }
    public void Dispose() { if (disposed) return; disposed = true; lifetime.Cancel(); timer.Stop(); lan.Changed -= OnChanged; client?.Dispose(); lan.Endpoint.CancelPairing(); lifetime.Dispose(); }
}
