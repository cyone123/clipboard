using Clip.Lan;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Windows.ApplicationModel.DataTransfer;

namespace Clip;

internal sealed class LanSettingsControl : UserControl, IDisposable
{
    private readonly HistoryService history;
    private readonly LanManager lan;
    private readonly Func<ConfirmationDialog, Task<ContentDialogResult>> showDialog;
    private readonly bool embeddedInSync;
    private readonly StackPanel panel = new() { Spacing = 10 };
    private readonly TextBlock status = new() { FontSize = 14, FontWeight = FontWeights.SemiBold, TextWrapping = TextWrapping.Wrap };
    private readonly TextBlock description = SyncSettingsControl.SecondaryText("");
    private readonly TextBlock countdown = SyncSettingsControl.SecondaryText("");
    private readonly InfoBar problem = new() { IsClosable = false, Severity = InfoBarSeverity.Warning, IsOpen = false };
    private readonly TextBlock pairTitle = new() { FontSize = 14, FontWeight = FontWeights.SemiBold, TextWrapping = TextWrapping.Wrap, HorizontalAlignment = HorizontalAlignment.Center };
    private readonly TextBlock code = new() { FontSize = 28, FontWeight = FontWeights.SemiBold, CharacterSpacing = 120, HorizontalAlignment = HorizontalAlignment.Center, IsTextSelectionEnabled = true };
    private readonly TextBlock connectionInfo = new() { FontSize = 12, TextWrapping = TextWrapping.Wrap, IsTextSelectionEnabled = true };
    private readonly TextBlock discoveredHint = SyncSettingsControl.SecondaryText("点击设备名称自动填入地址");
    private readonly Border devicesCard;
    private readonly StackPanel addDevices = new() { Spacing = 10 };
    private readonly Border pairCard;
    private readonly StackPanel devices = new() { Spacing = 8 }, discovered = new() { Spacing = 6 };
    private readonly TextBox address = new() { Header = "对方电脑地址", PlaceholderText = "https://192.168.1.10:47381/" };
    private readonly NumberBox port;
    private readonly ToggleSwitch update = new()
    {
        Header = "自动更新本机剪贴板",
        OffContent = "仅同步到历史记录",
        OnContent = "收到新内容时同步写入系统剪贴板"
    };
    private readonly Button main, reconnect, retryContent, pairing, confirm, connect, copyAddress;
    private readonly Microsoft.UI.Dispatching.DispatcherQueueTimer timer;
    private CancellationTokenSource? visit;
    private CancellationTokenSource? pairLifetime;
    private PairingClient? client;
    private string? clientCode, uiProblem;
    private bool clientConfirmed, disposed, busy;
    private bool refreshing;
    private int operations;
    internal bool HasPendingOperation => operations > 0;
    internal bool IsActive => visit is not null;
    internal bool RefreshTimerRunning => timer.IsRunning;
    private string deviceKey = "", foundKey = "";

    internal LanSettingsControl(HistoryService history, LanManager lan, Func<ConfirmationDialog, Task<ContentDialogResult>> showDialog, bool embeddedInSync = false)
    {
        this.history = history;
        this.lan = lan;
        this.showDialog = showDialog;
        this.embeddedInSync = embeddedInSync;

        port = new NumberBox
        {
            Header = embeddedInSync ? "本机监听端口（关闭同步后可修改）" : "本机监听端口（关闭 LAN 后可修改）",
            Minimum = 1024,
            Maximum = 65535,
            SpinButtonPlacementMode = NumberBoxSpinButtonPlacementMode.Compact,
            Value = lan.Port
        };

        if (!embeddedInSync)
            panel.Children.Add(new TextBlock { Text = "局域网同步", FontWeight = FontWeights.SemiBold });

        // Status & Realtime Card
        var statusCardContent = new StackPanel { Spacing = 12 };
        var headerGroup = new StackPanel { Spacing = 2 };
        headerGroup.Children.Add(status);
        headerGroup.Children.Add(description);
        statusCardContent.Children.Add(headerGroup);

        main = ActionButton("开启 LAN", ToggleLan, true);
        statusCardContent.Children.Add(main);
        statusCardContent.Children.Add(problem);

        reconnect = ActionButton("重新连接设备", () => { lan.Retry(); return Task.CompletedTask; });
        statusCardContent.Children.Add(reconnect);

        retryContent = ActionButton("重试未完成的同步", () => { lan.RetryIncompleteSync(); return Task.CompletedTask; });
        statusCardContent.Children.Add(retryContent);

        update.Toggled += (_, _) => { if (IsActive && !refreshing) lan.SetRealtime(update.IsOn); };
        statusCardContent.Children.Add(update);
        statusCardContent.Children.Add(SyncSettingsControl.SecondaryText("仅影响这台电脑。收到其他设备的新复制时自动写入剪贴板（不会自动粘贴或加入队列）；如需双向实时同步，请在两端同时开启。"));
        panel.Children.Add(SyncSettingsControl.Card(statusCardContent));

        // Pairing & Devices Card
        var devicesContent = new StackPanel { Spacing = 14 };
        addDevices.Children.Add(new TextBlock { Text = "添加设备", FontSize = 14, FontWeight = FontWeights.SemiBold });
        addDevices.Children.Add(SyncSettingsControl.SecondaryText("配对后，设备间可自动同步历史记录与收藏；各自的粘贴队列保持独立。"));

        pairing = ActionButton("允许新设备配对", () =>
        {
            CancelClient();
            if (lan.Pair.Seconds > 0) lan.CancelPairing();
            else lan.OpenPairing();
            return Task.CompletedTask;
        });
        addDevices.Children.Add(pairing);
        addDevices.Children.Add(countdown);

        var pairCardContent = new StackPanel { Spacing = 10 };
        pairCardContent.Children.Add(pairTitle);
        pairCardContent.Children.Add(code);
        var verifyHint = SyncSettingsControl.SecondaryText("请核对两台设备上显示的 6 位数字，确认完全一致后再点击确认。");
        verifyHint.HorizontalAlignment = HorizontalAlignment.Center;
        pairCardContent.Children.Add(verifyHint);

        var pairButtons = new Grid { ColumnSpacing = 8 };
        pairButtons.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        pairButtons.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        var cancelPair = ActionButton("取消", () => { CancelClient(); lan.CancelPairing(); return Task.CompletedTask; });
        confirm = ActionButton("确认配对", Confirm);
        if (SyncSettingsControl.TryResource<Style>("AccentButtonStyle") is { } accent) confirm.Style = accent;
        pairButtons.Children.Add(cancelPair);
        Grid.SetColumn(confirm, 1);
        pairButtons.Children.Add(confirm);
        pairCardContent.Children.Add(pairButtons);

        pairCard = new Border
        {
            Padding = new Thickness(14),
            CornerRadius = new CornerRadius(8),
            Background = SyncSettingsControl.TryResource<Brush>("CardBackgroundFillColorSecondaryBrush"),
            BorderBrush = SyncSettingsControl.TryResource<Brush>("CardStrokeColorDefaultBrush"),
            BorderThickness = new Thickness(1),
            Child = pairCardContent
        };
        addDevices.Children.Add(pairCard);

        var outgoing = new StackPanel { Spacing = 10 };
        outgoing.Children.Add(SyncSettingsControl.SecondaryText("手机端请在 App 中直接连接本机；如需配对另一台 Windows 电脑，可搜索附近设备或手动输入地址。"));
        outgoing.Children.Add(ActionButton("搜索附近的电脑", () => { lan.Discover(); return Task.CompletedTask; }));
        discoveredHint.Visibility = Visibility.Collapsed;
        outgoing.Children.Add(discoveredHint);
        outgoing.Children.Add(discovered);
        outgoing.Children.Add(address);
        connect = ActionButton("发起配对", StartPair, true);
        outgoing.Children.Add(connect);
        addDevices.Children.Add(new Expander { Header = "连接另一台电脑", Content = outgoing, HorizontalAlignment = HorizontalAlignment.Stretch });

        devicesContent.Children.Add(addDevices);
        devicesContent.Children.Add(new TextBlock { Text = "已配对设备", FontSize = 14, FontWeight = FontWeights.SemiBold });
        devicesContent.Children.Add(devices);

        devicesCard = SyncSettingsControl.Card(devicesContent);
        panel.Children.Add(devicesCard);

        // Connection Info Card
        var details = new StackPanel { Spacing = 10 };
        details.Children.Add(connectionInfo);
        copyAddress = ActionButton("复制本机地址", CopyAddressesAsync);
        details.Children.Add(copyAddress);
        details.Children.Add(port);
        details.Children.Add(SyncSettingsControl.SecondaryText("若手机未能自动发现本机，可在手机端手动输入以上地址。防火墙仅需放行专用网络下的该端口，切勿对公网开放。"));
        panel.Children.Add(SyncSettingsControl.Card(new Expander { Header = "连接信息与端口", Content = details, HorizontalAlignment = HorizontalAlignment.Stretch }));

        Content = panel;
        timer = DispatcherQueue.CreateTimer();
        timer.Interval = TimeSpan.FromSeconds(1);
        Loaded += Control_Loaded;
    }

    internal void Enter()
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        if (IsActive) return;
        visit = new();
        uiProblem = null;
        address.Text = "";
        port.Value = lan.Port;
        refreshing = true;
        try { update.IsOn = lan.ReceiveRealtime; }
        finally { refreshing = false; }
        lan.Changed += OnChanged;
        timer.Tick += Timer_Tick;
        if (IsLoaded) timer.Start();
        Refresh();
    }

    private bool Current(CancellationToken token) => !disposed && visit?.Token == token && !token.IsCancellationRequested;
    private static void Show(UIElement element, bool visible) => element.Visibility = visible ? Visibility.Visible : Visibility.Collapsed;

    private Button ActionButton(string label, Func<Task> action, bool exclusive = false)
    {
        var button = new Button { Content = label, HorizontalAlignment = HorizontalAlignment.Stretch };
        button.Click += async (_, _) =>
        {
            if (visit is not { } session || (exclusive && busy)) return;
            var token = session.Token;
            button.IsEnabled = false;
            uiProblem = null;
            if (exclusive) busy = true;
            Refresh();
            operations++;
            try { await action(); }
            catch (OperationCanceledException) { }
            catch (Exception ex)
            {
                Diagnostics.Log("lan-settings", ex);
                if (Current(token)) uiProblem = "操作未完成。请检查设备地址、对方是否在线以及配对窗口是否已开启，然后重试。";
            }
            finally
            {
                operations--;
                if (exclusive) busy = false;
                if (!disposed) { button.IsEnabled = true; if (IsActive) Refresh(); }
            }
        };
        return button;
    }

    private Task CopyAddressesAsync()
    {
        var text = Addresses(lan.Port);
        if (string.IsNullOrWhiteSpace(text)) return Task.CompletedTask;
        var package = new DataPackage();
        package.SetText(text);
        Clipboard.SetContent(package);
        return Task.CompletedTask;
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
            var dialog = new ConfirmationDialog
            {
                Title = "开启局域网同步？",
                PrimaryButtonText = "开启并同步",
                CloseButtonText = "取消",
                DefaultButton = ContentDialogButton.Close,
                Content = $"当前保留 {stats.Total:N0} 条历史记录（含 {stats.Favorites:N0} 条收藏，图片共 {stats.ImageBytes / 1048576d:0.#} MiB）。\n\n开启后将与已配对的可信设备共享这些历史；本机也会在局域网内中继已配对设备的历史。既往已删除内容与粘贴队列不会同步。"
            };
            if (await showDialog(dialog) != ContentDialogResult.Primary || !Current(token)) return;
        }
        await lan.Enable((int)port.Value);
    }

    private async Task StartPair()
    {
        if(lan.IsRemote) { await lan.StartRemotePairing(address.Text.Trim()); return; }
        if (!lan.Enabled || visit is not { } session) return;
        CancelClient();
        lan.CancelPairing();
        var candidate = new PairingClient(lan.Identity, address.Text.Trim());
        var attempt = CancellationTokenSource.CreateLinkedTokenSource(session.Token);
        attempt.CancelAfter(TimeSpan.FromSeconds(120));
        client = candidate;
        pairLifetime = attempt;
        Refresh();
        try
        {
            await candidate.Start(attempt.Token);
            if (client == candidate && !disposed) clientCode = candidate.Code;
        }
        catch
        {
            if (client == candidate) CancelClient();
            throw;
        }
    }

    private async Task Confirm()
    {
        if(lan.IsRemote) { await lan.ConfirmRemotePairing(); return; }
        if (client is null)
        {
            lan.Endpoint.ConfirmPairing(lan.Pair.Code ?? throw new InvalidOperationException());
            return;
        }
        var candidate = client;
        var token = pairLifetime!.Token;
        clientConfirmed = true;
        Refresh();
        try
        {
            var complete = await candidate.Confirm(token);
            while (!complete && client == candidate)
            {
                await Task.Delay(1000, token);
                complete = await candidate.Status(token);
            }
            if (complete && client == candidate && !disposed && !token.IsCancellationRequested)
            {
                history.Repository.SavePeer(new(candidate.Server!, candidate.Address));
                CancelClient();
                lan.Retry();
            }
        }
        catch
        {
            if (client == candidate) CancelClient();
            throw;
        }
    }

    private async Task RevokePeerAsync(TrustedPeer peer)
    {
        if (visit is not { } session) return;
        var token = session.Token;
        var dialog = new ConfirmationDialog
        {
            Title = "移除已配对设备？",
            Content = $"移除后，将不再与“{peer.Hello.Name}”同步剪贴板历史；本机已保存的历史记录会保留。",
            PrimaryButtonText = "移除",
            CloseButtonText = "取消",
            DefaultButton = ContentDialogButton.Close
        };
        if (await showDialog(dialog) != ContentDialogResult.Primary || !Current(token)) return;
        await lan.Revoke(peer.Hello.DeviceId);
    }

    private void CancelClient()
    {
        var old = client;
        client = null;
        clientCode = null;
        clientConfirmed = false;
        pairLifetime?.Cancel();
        pairLifetime?.Dispose();
        pairLifetime = null;
        old?.Dispose();
    }

    private void OnChanged() => DispatcherQueue.TryEnqueue(Refresh);
    private void Timer_Tick(Microsoft.UI.Dispatching.DispatcherQueueTimer sender, object args) => Refresh();
    private void Control_Loaded(object sender, RoutedEventArgs args)
    {
        if (!IsActive) return;
        timer.Start();
        Refresh();
    }

    private void Refresh()
    {
        if (!IsActive) return;
        if (pairLifetime?.IsCancellationRequested == true)
        {
            CancelClient();
            uiProblem = "配对已超时，请重新发起配对。";
        }

        var peers = history.Repository.Peers();
        var seconds = lan.Pair.Seconds;
        var outgoing = client is not null || lan.Pair.Outgoing;
        var displayedCode = client is not null ? clientCode : lan.Pair.Code;
        var state = new LanSettingsState(
            lan.Enabled,
            peers.Count,
            peers.Count(p => lan.IsConnected(p.Hello.DeviceId)),
            lan.HasConnectionErrors,
            lan.HasContentErrors,
            seconds,
            outgoing || lan.Pair.Pending,
            displayedCode is not null,
            client is not null ? clientConfirmed : lan.Pair.Confirmed);

        status.Text = state.Summary;
        description.Text = state.Description;

        if (embeddedInSync)
        {
            Show(main, !lan.Enabled);
            main.Content = busy ? "正在处理…" : "重试开启局域网同步";
        }
        else
        {
            Show(main, true);
            main.Content = busy ? "正在处理…" : state.MainAction;
        }
        main.IsEnabled = !busy;

        connect.IsEnabled = !busy && lan.Enabled && !outgoing;
        port.IsEnabled = !busy && !lan.Enabled;

        var issue = uiProblem ?? (lan.Enabled ? lan.ConnectionProblem ?? lan.Problem : null) ?? "";
        problem.Message = issue;
        problem.IsOpen = issue.Length > 0;

        Show(reconnect, state.ShowReconnect);
        Show(retryContent, state.ShowContentRetry);
        Show(addDevices, lan.Enabled);

        pairing.IsEnabled = !outgoing && !busy;
        pairing.Content = seconds > 0 ? "停止等待新设备" : "允许新设备配对";
        countdown.Text = state.ShowPairing ? $"配对窗口剩余 {seconds / 60:00}:{seconds % 60:00}" : state.Countdown;
        Show(countdown, seconds > 0);

        Show(pairCard, state.ShowPairing);
        Show(code, state.HasCode);
        Show(confirm, state.ShowConfirm);
        pairTitle.Text = !state.HasCode
            ? "正在生成配对码…"
            : client is not null
                ? $"与 {client.Server?.Name} 核对配对码"
                : $"与 {lan.Pair.Name} 核对配对码";
        code.Text = displayedCode ?? "";
        AutomationProperties.SetName(code, "配对码 " + string.Join(" ", code.Text.ToCharArray()));
        confirm.Content = state.Confirmed ? "已确认，等待对方…" : "确认配对";
        confirm.IsEnabled = state.CanConfirm;

        var key = lan.Enabled + "|" + string.Join("|", peers.Select(p => p.Hello.DeviceId + p.Hello.Name + lan.IsConnected(p.Hello.DeviceId)));
        if (key != deviceKey)
        {
            deviceKey = key;
            devices.Children.Clear();
            if (peers.Count == 0)
            {
                devices.Children.Add(SyncSettingsControl.SecondaryText("暂无已配对设备。"));
            }
            foreach (var peer in peers)
            {
                var row = new Grid { ColumnSpacing = 12 };
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

                var info = new StackPanel { Spacing = 2, VerticalAlignment = VerticalAlignment.Center };
                info.Children.Add(new TextBlock { Text = peer.Hello.Name, FontSize = 14, FontWeight = FontWeights.SemiBold, TextTrimming = TextTrimming.CharacterEllipsis });
                var peerState = !lan.Enabled ? "同步已关闭" : lan.IsConnected(peer.Hello.DeviceId) ? "已连接" : "等待设备上线";
                info.Children.Add(SyncSettingsControl.SecondaryText(peerState));
                row.Children.Add(info);

                var removeButton = ActionButton("移除", () => RevokePeerAsync(peer), true);
                removeButton.HorizontalAlignment = HorizontalAlignment.Right;
                removeButton.VerticalAlignment = VerticalAlignment.Center;
                Grid.SetColumn(removeButton, 1);
                row.Children.Add(removeButton);

                devices.Children.Add(new Border
                {
                    Padding = new Thickness(12, 10, 12, 10),
                    CornerRadius = new CornerRadius(8),
                    Background = SyncSettingsControl.TryResource<Brush>("CardBackgroundFillColorSecondaryBrush"),
                    Child = row
                });
            }
        }

        var found = lan.Found;
        key = string.Join("|", found.Select(f => f.Address));
        if (key != foundKey)
        {
            foundKey = key;
            discovered.Children.Clear();
            Show(discoveredHint, found.Length > 0);
            foreach (var result in found)
                discovered.Children.Add(ActionButton(result.Name, () => { address.Text = result.Address; return Task.CompletedTask; }));
        }

        var localAddresses = lan.Enabled ? Addresses(lan.Port) : "";
        connectionInfo.Text = !lan.Enabled
            ? "开启局域网同步后将显示本机连接地址。"
            : string.IsNullOrWhiteSpace(localAddresses)
                ? "暂未检测到可用的局域网 IPv4 地址。"
                : "本机地址：\n" + localAddresses;
        Show(copyAddress, lan.Enabled && !string.IsNullOrWhiteSpace(localAddresses));
    }

    private static string Addresses(int port) => string.Join("\n", System.Net.NetworkInformation.NetworkInterface.GetAllNetworkInterfaces()
        .Where(n => n.OperationalStatus == System.Net.NetworkInformation.OperationalStatus.Up)
        .SelectMany(n => n.GetIPProperties().UnicastAddresses)
        .Where(a => a.Address.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork && !System.Net.IPAddress.IsLoopback(a.Address) && LanHttpsHost.LocalAddress(a.Address))
        .Select(a => $"https://{a.Address}:{port}/")
        .Distinct());

    internal void Leave()
    {
        if (visit is not { } session) return;
        visit = null;
        session.Cancel();
        session.Dispose();
        timer.Stop();
        lan.Changed -= OnChanged;
        // Stop only prevents ticks; the native timer still holds its delegate. That
        // delegate roots this control and, via showDialog, the entire settings page.
        timer.Tick -= Timer_Tick;
        CancelClient();
        lan.CancelPairing();
    }

    public void Dispose()
    {
        if (disposed) return;
        Leave();
        disposed = true;
        Loaded -= Control_Loaded;
        Content = null;
    }
}
