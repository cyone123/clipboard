using Clip.Lan;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;

namespace Clip;

internal sealed class LanSettingsControl : UserControl, IDisposable
{
    private readonly HistoryService history;
    private readonly LanManager lan;
    private readonly Func<ContentDialog, Task<ContentDialogResult>> showDialog;
    private readonly StackPanel panel = new() { Spacing = 12 };
    private readonly TextBlock status = Text("", 16), description = Text(""), problem = Text(""), countdown = Text("");
    private readonly TextBlock pairTitle = Text("核对两端短码", 16), code = Text("", 28), connectionInfo = Text("");
    private readonly StackPanel addDevices = new() { Spacing = 10 }, pairCard = new() { Spacing = 10 };
    private readonly StackPanel devices = new() { Spacing = 8 }, discovered = new() { Spacing = 8 };
    private readonly TextBox address = new() { Header = "另一台电脑的地址", PlaceholderText = "https://192.168.1.10:47381/" };
    private readonly NumberBox port = new() { Header = "本机监听端口（关闭 LAN 后可修改）", Minimum = 1024, Maximum = 65535 };
    private readonly ToggleSwitch update = new() { Header = "实时更新本机剪贴板", OffContent = "仅同步历史", OnContent = "接收其他设备的新复制" };
    private readonly Button main, reconnect, retryContent, pairing, confirm, connect;
    private readonly Microsoft.UI.Dispatching.DispatcherQueueTimer timer;
    private CancellationTokenSource? visit;
    private CancellationTokenSource? pairLifetime;
    private PairingClient? client;
    private string? clientCode, uiProblem;
    private bool clientConfirmed, disposed, busy;
    private bool refreshing;
    internal bool IsActive => visit is not null;
    internal bool RefreshTimerRunning => timer.IsRunning;
    private string deviceKey = "", foundKey = "";

    internal LanSettingsControl(HistoryService history, LanManager lan, Func<ContentDialog, Task<ContentDialogResult>> showDialog)
    {
        this.history = history; this.lan = lan; this.showDialog = showDialog; port.Value = lan.Port;
        panel.Children.Add(Text("局域网同步", 20));
        panel.Children.Add(status); panel.Children.Add(description);
        main = ActionButton("开启 LAN", ToggleLan, true); panel.Children.Add(main);
        panel.Children.Add(problem);
        reconnect = ActionButton("重新连接设备", () => { lan.Retry(); return Task.CompletedTask; }); panel.Children.Add(reconnect);
        retryContent = ActionButton("重试未完成的同步", () => { lan.RetryIncompleteSync(); return Task.CompletedTask; }); panel.Children.Add(retryContent);
        update.Toggled += (_, _) => { if (IsActive && !refreshing) lan.SetRealtime(update.IsOn); };
        panel.Children.Add(update);
        panel.Children.Add(Text("只决定这台电脑是否接收。只在手机开启：电脑→手机；两端开启：双向实时复制。不会自动粘贴或加入队列。"));

        addDevices.Children.Add(Text("添加设备", 16));
        addDevices.Children.Add(Text("与这台电脑配对后，设备可交换电脑汇集的历史和收藏；队列保持各自独立。"));
        pairing = ActionButton("允许新设备配对", () => { CancelClient(); if (lan.Endpoint.PairingSecondsRemaining > 0) lan.Endpoint.CancelPairing(); else lan.Endpoint.OpenPairing(); return Task.CompletedTask; });
        addDevices.Children.Add(pairing); addDevices.Children.Add(countdown);
        pairCard.Children.Add(pairTitle); pairCard.Children.Add(code);
        pairCard.Children.Add(Text("仅当两台设备显示的六位数字完全一致时确认。不一致请取消。"));
        confirm = ActionButton("短码一致，确认配对", Confirm); pairCard.Children.Add(confirm);
        pairCard.Children.Add(ActionButton("取消配对", () => { CancelClient(); lan.Endpoint.CancelPairing(); return Task.CompletedTask; }));
        addDevices.Children.Add(pairCard);

        var outgoing = new StackPanel { Spacing = 10 };
        outgoing.Children.Add(Text("手机请直接连接这台电脑。以下入口用于连接另一台 Windows 电脑。"));
        outgoing.Children.Add(ActionButton("查找附近的电脑", () => { lan.Discover(); return Task.CompletedTask; }));
        outgoing.Children.Add(discovered); outgoing.Children.Add(address);
        connect = ActionButton("连接并核对短码", StartPair, true); outgoing.Children.Add(connect);
        addDevices.Children.Add(new Expander { Header = "连接另一台电脑", Content = outgoing, HorizontalAlignment = HorizontalAlignment.Stretch });
        panel.Children.Add(addDevices);
        panel.Children.Add(Text("已配对设备", 16)); panel.Children.Add(devices);

        var details = new StackPanel { Spacing = 10 };
        connectionInfo.IsTextSelectionEnabled = true; details.Children.Add(connectionInfo); details.Children.Add(port);
        details.Children.Add(Text("手机发现不到电脑时，手动填写以上局域网地址。防火墙仅允许专用网络上的本机端口；不要开放公网端口。"));
        panel.Children.Add(new Expander { Header = "连接信息", Content = details, HorizontalAlignment = HorizontalAlignment.Stretch });
        Content = panel;
        timer = DispatcherQueue.CreateTimer(); timer.Interval = TimeSpan.FromSeconds(1);
        Loaded += Control_Loaded;
    }

    internal void Enter()
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        if (IsActive) return;
        visit = new(); uiProblem = null; address.Text = ""; port.Value = lan.Port;
        refreshing = true;
        try { update.IsOn = lan.ReceiveRealtime; }
        finally { refreshing = false; }
        lan.Changed += OnChanged; timer.Tick += Timer_Tick;
        if (IsLoaded) timer.Start();
        Refresh();
    }
    private bool Current(CancellationToken token) => !disposed && visit?.Token == token && !token.IsCancellationRequested;

    private static TextBlock Text(string text, double size = 12) => new() { Text = text, FontSize = size, TextWrapping = TextWrapping.Wrap };
    private static void Show(UIElement element, bool visible) => element.Visibility = visible ? Visibility.Visible : Visibility.Collapsed;
    private Button ActionButton(string label, Func<Task> action, bool exclusive = false)
    {
        var button = new Button { Content = label, HorizontalAlignment = HorizontalAlignment.Stretch };
        button.Click += async (_, _) =>
        {
            if (visit is not { } session || (exclusive && busy)) return;
            var token = session.Token;
            button.IsEnabled = false; uiProblem = null; if (exclusive) busy = true;
            Refresh();
            try { await action(); }
            catch (OperationCanceledException) { }
            catch (Exception ex) { Diagnostics.Log("lan-settings", ex); if (Current(token)) uiProblem = "操作未完成。请检查地址、设备是否在线及配对窗口，然后重试。"; }
            finally { if (exclusive) busy = false; if (!disposed) { button.IsEnabled = true; if (IsActive) Refresh(); } }
        };
        return button;
    }

    private async Task ToggleLan()
    {
        if (visit is not { } session) return;
        var token = session.Token;
        if (lan.Enabled) { CancelClient(); await lan.Disable(); return; }
        if (!double.IsFinite(port.Value) || port.Value != Math.Truncate(port.Value)) throw new InvalidDataException();
        if (!history.Repository.HasLanHistoryConsent)
        {
            var stats = await Task.Run(history.Repository.Statistics, token);
            if (!Current(token)) return;
            var dialog = new ContentDialog { Title = "开启局域网同步？", PrimaryButtonText = "开启并同步历史", CloseButtonText = "取消", DefaultButton = ContentDialogButton.Close,
                Content = $"当前保留 {stats.Total:N0} 条历史（收藏 {stats.Favorites:N0} 条），图片 {stats.ImageBytes / 1048576d:0.#} MiB。\n\n这些历史将与已配对设备共享；这台电脑也会中继各设备的历史。既往已删除内容和队列不会导出。" };
            if (await showDialog(dialog) != ContentDialogResult.Primary || !Current(token)) return;
        }
        await lan.Enable((int)port.Value);
    }

    private async Task StartPair()
    {
        if (!lan.Enabled || visit is not { } session) return;
        CancelClient(); lan.Endpoint.CancelPairing();
        var candidate = new PairingClient(lan.Identity, address.Text.Trim());
        var attempt = CancellationTokenSource.CreateLinkedTokenSource(session.Token); attempt.CancelAfter(TimeSpan.FromSeconds(120));
        client = candidate; pairLifetime = attempt; Refresh();
        try { await candidate.Start(attempt.Token); if (client == candidate && !disposed) clientCode = candidate.Code; }
        catch { if (client == candidate) CancelClient(); throw; }
    }

    private async Task Confirm()
    {
        if (client is null) { lan.Endpoint.ConfirmPairing(lan.Endpoint.PairCode ?? throw new InvalidOperationException()); return; }
        var candidate = client; var token = pairLifetime!.Token;
        clientConfirmed = true; Refresh();
        try
        {
            var complete = await candidate.Confirm(token);
            while (!complete && client == candidate) { await Task.Delay(1000, token); complete = await candidate.Status(token); }
            if (complete && client == candidate && !disposed && !token.IsCancellationRequested)
            { history.Repository.SavePeer(new(candidate.Server!, candidate.Address)); CancelClient(); lan.Retry(); }
        }
        catch { if (client == candidate) CancelClient(); throw; }
    }

    private void CancelClient()
    {
        var old = client; client = null; clientCode = null; clientConfirmed = false;
        pairLifetime?.Cancel(); pairLifetime?.Dispose(); pairLifetime = null; old?.Dispose();
    }
    private void OnChanged() => DispatcherQueue.TryEnqueue(Refresh);
    private void Timer_Tick(Microsoft.UI.Dispatching.DispatcherQueueTimer sender, object args) => Refresh();
    private void Control_Loaded(object sender, RoutedEventArgs args)
    {
        if (!IsActive) return;
        timer.Start(); Refresh();
    }
    private void Refresh()
    {
        if (!IsActive) return;
        if (pairLifetime?.IsCancellationRequested == true) { CancelClient(); uiProblem = "配对已过期，请重新开始。"; }
        var peers = history.Repository.Peers();
        var seconds = lan.Endpoint.PairingSecondsRemaining;
        var displayedCode = client is not null ? clientCode : lan.Endpoint.PairCode;
        var state = new LanSettingsState(lan.Enabled, peers.Count, peers.Count(p => lan.IsConnected(p.Hello.DeviceId)), lan.HasConnectionErrors,
            lan.HasContentErrors, seconds, client is not null || lan.Endpoint.HasPendingPair, displayedCode is not null, client is not null ? clientConfirmed : lan.Endpoint.PairConfirmedLocally);
        status.Text = state.Summary; description.Text = state.Description;
        main.Content = busy ? "正在处理…" : state.MainAction; main.IsEnabled = !busy;
        connect.IsEnabled = !busy && lan.Enabled && client is null; port.IsEnabled = !busy && !lan.Enabled;
        problem.Text = uiProblem ?? (lan.Enabled ? lan.ConnectionProblem ?? lan.Problem : null) ?? ""; Show(problem, problem.Text.Length > 0);
        Show(reconnect, state.ShowReconnect); Show(retryContent, state.ShowContentRetry);
        Show(addDevices, lan.Enabled); pairing.IsEnabled = client is null && !busy;
        pairing.Content = seconds > 0 ? "停止等待新设备" : "允许新设备配对";
        countdown.Text = state.ShowPairing ? $"配对剩余 {seconds / 60:00}:{seconds % 60:00}" : state.Countdown; Show(countdown, seconds > 0);
        Show(pairCard, state.ShowPairing); Show(code, state.HasCode); Show(confirm, state.ShowConfirm);
        pairTitle.Text = !state.HasCode ? "正在生成配对短码…" : client is not null ? $"与 {client.Server?.Name} 核对短码" : $"与 {lan.Endpoint.PairName} 核对短码";
        code.Text = displayedCode ?? ""; AutomationProperties.SetName(code, "配对短码 " + string.Join(" ", code.Text.ToCharArray()));
        confirm.Content = state.Confirmed ? "已确认，等待对方确认" : "短码一致，确认配对"; confirm.IsEnabled = state.CanConfirm;
        var key = lan.Enabled + "|" + string.Join("|", peers.Select(p => p.Hello.DeviceId + p.Hello.Name + lan.IsConnected(p.Hello.DeviceId)));
        if (key != deviceKey)
        {
            deviceKey = key; devices.Children.Clear();
            if (peers.Count == 0) devices.Children.Add(Text("还没有配对设备。"));
            foreach (var peer in peers)
            {
                var row = new StackPanel { Spacing = 4 };
                row.Children.Add(Text(peer.Hello.Name + " · " + (!lan.Enabled ? "LAN 已关闭" : lan.IsConnected(peer.Hello.DeviceId) ? "已连接" : "等待设备上线"), 14));
                row.Children.Add(ActionButton("移除设备", () => lan.Revoke(peer.Hello.DeviceId), true)); devices.Children.Add(row);
            }
        }
        var found = lan.Found; key = string.Join("|", found.Select(f => f.Address));
        if (key != foundKey)
        {
            foundKey = key; discovered.Children.Clear();
            foreach (var result in found) discovered.Children.Add(ActionButton(result.Name, () => { address.Text = result.Address; return Task.CompletedTask; }));
        }
        connectionInfo.Text = lan.Enabled ? "本机地址：\n" + Addresses(lan.Port) : "开启 LAN 后显示本机连接地址。";
    }
    private static string Addresses(int port) => string.Join("\n", System.Net.NetworkInformation.NetworkInterface.GetAllNetworkInterfaces()
        .Where(n => n.OperationalStatus == System.Net.NetworkInformation.OperationalStatus.Up).SelectMany(n => n.GetIPProperties().UnicastAddresses)
        .Where(a => a.Address.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork && !System.Net.IPAddress.IsLoopback(a.Address) && LanHttpsHost.LocalAddress(a.Address))
        .Select(a => $"https://{a.Address}:{port}/").Distinct());
    internal void Leave()
    {
        if (visit is not { } session) return;
        visit = null; session.Cancel(); session.Dispose(); timer.Stop(); lan.Changed -= OnChanged;
        // Stop only prevents ticks; the native timer still holds its delegate. That
        // delegate roots this control and, via showDialog, the entire settings page.
        timer.Tick -= Timer_Tick;
        CancelClient(); lan.Endpoint.CancelPairing();
    }
    public void Dispose()
    {
        if (disposed) return;
        Leave(); disposed = true;
        Loaded -= Control_Loaded;
        Content = null;
    }
}
