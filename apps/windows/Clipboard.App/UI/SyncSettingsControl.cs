using Clip.Lan;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;

namespace Clip;

internal sealed class SyncSettingsControl : UserControl, IDisposable
{
    private readonly WebDavManager dav;
    private readonly LanSettingsControl lanPanel;
    private readonly ComboBox channel = new()
    {
        Header = "同步方式",
        HorizontalAlignment = HorizontalAlignment.Stretch,
        ItemsSource = new[] { "不启用同步", "局域网同步（推荐）", "WebDAV 云同步" }
    };
    private readonly TextBlock channelHint = SecondaryText("");
    private readonly InfoBar notice = new() { IsClosable = false, Severity = InfoBarSeverity.Warning, IsOpen = false };
    private readonly Border cloudCard;
    private readonly TextBlock davStatusTitle = new() { FontSize = 14, FontWeight = FontWeights.SemiBold, TextWrapping = TextWrapping.Wrap };
    private readonly TextBlock davStatusDetail = SecondaryText("");
    private readonly ProgressRing davProgress = new() { Width = 18, Height = 18, Visibility = Visibility.Collapsed };
    private readonly TextBox endpoint = new() { Header = "服务器地址 (HTTPS)", PlaceholderText = "https://dav.jianguoyun.com/dav/" };
    private readonly TextBox directory = new() { Header = "远端同步目录", PlaceholderText = "例如：clipboard/v1/" };
    private readonly TextBox user = new() { Header = "用户名", PlaceholderText = "输入 WebDAV 账号用户名" };
    private readonly PasswordBox password = new() { Header = "应用密码" };
    private readonly ToggleSwitch automatic = new()
    {
        Header = "后台自动同步",
        OffContent = "仅手动同步",
        OnContent = "Clip 运行期间每 5 分钟同步一次"
    };
    private readonly Button sync = new() { Content = "立即同步", HorizontalAlignment = HorizontalAlignment.Stretch };
    private readonly Microsoft.UI.Dispatching.DispatcherQueueTimer timer;
    private string? localError;
    private bool refreshing, disposed, active;
    private int operations;
    internal bool HasPendingOperation => operations > 0 || lanPanel.HasPendingOperation;

    internal WeakReference LanControlReference => new(lanPanel);

    internal SyncSettingsControl(HistoryService history, LanManager lan, WebDavManager dav, Func<ConfirmationDialog, Task<ContentDialogResult>> showDialog)
    {
        this.dav = dav;
        var root = new StackPanel { Spacing = 10 };
        root.Children.Add(new TextBlock { Text = "多设备同步", FontWeight = FontWeights.SemiBold });

        var modePanel = new StackPanel { Spacing = 12 };
        modePanel.Children.Add(channel);
        modePanel.Children.Add(channelHint);
        modePanel.Children.Add(notice);
        root.Children.Add(Card(modePanel));

        lanPanel = new(history, lan, showDialog, embeddedInSync: true);
        root.Children.Add(lanPanel);

        endpoint.Text = dav.Endpoint;
        directory.Text = dav.Directory;
        user.Text = dav.User;
        automatic.IsOn = dav.Automatic;

        var cloud = new StackPanel { Spacing = 14 };
        var statusHeader = new Grid { ColumnSpacing = 12 };
        statusHeader.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        statusHeader.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        var statusTextPanel = new StackPanel { Spacing = 2 };
        statusTextPanel.Children.Add(davStatusTitle);
        statusTextPanel.Children.Add(davStatusDetail);
        statusHeader.Children.Add(statusTextPanel);
        Grid.SetColumn(davProgress, 1);
        davProgress.VerticalAlignment = VerticalAlignment.Center;
        statusHeader.Children.Add(davProgress);
        cloud.Children.Add(statusHeader);

        cloud.Children.Add(SecondaryText("提示：内容以明文保存在您的 WebDAV 服务器中；本地删除记录后，云端历史文件不会立即自动清除。"));
        cloud.Children.Add(endpoint);
        cloud.Children.Add(user);
        cloud.Children.Add(password);
        cloud.Children.Add(new Expander { Header = "同步路径设置", Content = directory, HorizontalAlignment = HorizontalAlignment.Stretch });

        var actionRow = new Grid { ColumnSpacing = 8 };
        actionRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        actionRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

        var probe = new Button { Content = "测试连接", HorizontalAlignment = HorizontalAlignment.Stretch };
        var save = new Button { Content = "保存配置", HorizontalAlignment = HorizontalAlignment.Stretch };
        if (TryResource<Style>("AccentButtonStyle") is { } accent) save.Style = accent;

        probe.Click += async (_, _) =>
        {
            if (disposed) return;
            localError = null;
            if (!ValidateInputs(requirePasswordWhenUnconfigured: true)) { Refresh(); return; }
            probe.IsEnabled = false;
            save.IsEnabled = false;
            operations++;
            try
            {
                await dav.Probe(endpoint.Text, directory.Text, user.Text, password.Password);
            }
            catch
            {
                localError = "服务器地址或凭据格式无效，请确认使用 https:// 地址并填写完整用户名与应用密码。";
            }
            finally
            {
                operations--;
                if (!disposed) { probe.IsEnabled = true; save.IsEnabled = true; Refresh(); }
            }
        };

        save.Click += async (_, _) =>
        {
            if (disposed) return;
            localError = null;
            if (!ValidateInputs(requirePasswordWhenUnconfigured: true)) { Refresh(); return; }
            save.IsEnabled = false;
            probe.IsEnabled = false;
            channel.IsEnabled = false;
            operations++;
            try
            {
                var target = WebDavManager.ComposeRoot(endpoint.Text, directory.Text);
                var profile = Protocol.Hash(Protocol.Utf8(target + "\n" + user.Text));
                if (history.Repository.DavGet(profile, "export") != "true")
                {
                    var scale = await Task.Run(history.Repository.Statistics);
                    if (disposed) return;
                    var dialog = new ConfirmationDialog
                    {
                        Title = "启用 WebDAV 同步？",
                        Content = $"将上传并同步当前 {scale.Total:N0} 条历史记录（含 {scale.Favorites:N0} 条收藏，图片共 {scale.ImageBytes / 1048576d:0.#} MiB）。\n\n• 仅同步历史与收藏，不同步队列\n• 内容将明文保存在您的 WebDAV 服务器中\n• 本地删除历史后，云端旧文件不会自动清理",
                        PrimaryButtonText = "确认并保存",
                        CloseButtonText = "取消",
                        DefaultButton = ContentDialogButton.Close
                    };
                    if (await showDialog(dialog) != ContentDialogResult.Primary || disposed) return;
                }
                await dav.Configure(endpoint.Text, directory.Text, user.Text, password.Password);
                password.Password = "";
            }
            catch
            {
                localError = "保存失败，请检查服务器地址、应用密码及系统凭据存储权限。";
            }
            finally
            {
                operations--;
                if (!disposed) { save.IsEnabled = true; probe.IsEnabled = true; channel.IsEnabled = true; Refresh(); }
            }
        };

        actionRow.Children.Add(probe);
        Grid.SetColumn(save, 1);
        actionRow.Children.Add(save);
        cloud.Children.Add(actionRow);

        sync.Click += (_, _) =>
        {
            if (disposed) return;
            if (dav.Running) dav.Cancel();
            else _ = dav.Sync(); // The manager owns this job and reports completion through Changed.
            Refresh();
        };
        cloud.Children.Add(sync);

        automatic.Toggled += (_, _) => { if (!refreshing) dav.SetAutomatic(automatic.IsOn); };
        cloud.Children.Add(automatic);

        cloudCard = Card(cloud);
        root.Children.Add(cloudCard);
        Content = root;

        channel.SelectionChanged += async (_, _) =>
        {
            if (refreshing || disposed || channel.SelectedIndex < 0) return;
            channel.IsEnabled = false;
            localError = null;
            operations++;
            try
            {
                var next = (SyncChannel)channel.SelectedIndex;
                if (next == SyncChannel.Lan && !history.Repository.HasLanHistoryConsent)
                {
                    var scale = await Task.Run(history.Repository.Statistics);
                    if (disposed) return;
                    var dialog = new ConfirmationDialog
                    {
                        Title = "开启局域网同步？",
                        Content = $"当前保留 {scale.Total:N0} 条历史记录（含 {scale.Favorites:N0} 条收藏，图片共 {scale.ImageBytes / 1048576d:0.#} MiB）。\n\n开启后将与已配对的可信设备共享这些历史；本机也会在局域网内中继已配对设备的历史。既往已删除内容与粘贴队列不会同步。",
                        PrimaryButtonText = "开启并同步",
                        CloseButtonText = "取消",
                        DefaultButton = ContentDialogButton.Close
                    };
                    if (await showDialog(dialog) != ContentDialogResult.Primary || disposed) return;
                }
                await dav.Coordinator.Select(next);
            }
            catch
            {
                localError = "同步方式切换失败，请检查本机端口是否被占用或网络权限设置。";
            }
            finally
            {
                operations--;
                if (!disposed) { channel.IsEnabled = true; Refresh(); }
            }
        };

        timer = DispatcherQueue.CreateTimer();
        timer.Interval = TimeSpan.FromSeconds(1);
        Refresh();
    }

    internal void Enter()
    {
        if (active) return;
        active = true;
        localError = null;
        timer.Tick += Tick;
        dav.Changed += OnChanged;
        timer.Start();
        Refresh();
    }

    internal void Leave()
    {
        if (!active) return;
        active = false;
        timer.Stop();
        timer.Tick -= Tick;
        dav.Changed -= OnChanged;
        lanPanel.Leave();
        password.Password = "";
    }

    private void Tick(Microsoft.UI.Dispatching.DispatcherQueueTimer sender, object args) => Refresh();
    private void OnChanged() => DispatcherQueue.TryEnqueue(Refresh);

    private bool ValidateInputs(bool requirePasswordWhenUnconfigured)
    {
        if (string.IsNullOrWhiteSpace(endpoint.Text) || !endpoint.Text.Trim().StartsWith("https://", StringComparison.OrdinalIgnoreCase))
        {
            localError = "请输入以 https:// 开头的有效 WebDAV 服务器地址。";
            return false;
        }
        if (string.IsNullOrWhiteSpace(user.Text) || user.Text.Contains(':'))
        {
            localError = "请输入有效的用户名（不能包含冒号）。";
            return false;
        }
        if (requirePasswordWhenUnconfigured && string.IsNullOrEmpty(password.Password) && string.IsNullOrEmpty(dav.Profile))
        {
            localError = "请输入应用密码。";
            return false;
        }
        return true;
    }

    private void Refresh()
    {
        if (disposed) return;
        refreshing = true;
        var current = dav.Coordinator.Channel;
        channel.SelectedIndex = (int)current;
        channelHint.Text = current switch
        {
            SyncChannel.Lan => "通过本地加密网络与同一局域网内的可信设备直接同步，数据不经过第三方服务器。",
            SyncChannel.WebDav => "通过您的 WebDAV 网盘同步历史记录与收藏（不含队列），不会自动写入系统剪贴板。",
            _ => "仅保存在本机。开启同步后，可在手机或另一台电脑间共享历史记录与收藏。"
        };

        lanPanel.Visibility = current == SyncChannel.Lan ? Visibility.Visible : Visibility.Collapsed;
        if (active && current == SyncChannel.Lan) lanPanel.Enter();
        else lanPanel.Leave();

        cloudCard.Visibility = current == SyncChannel.WebDav ? Visibility.Visible : Visibility.Collapsed;

        var configured = !string.IsNullOrEmpty(dav.Profile);
        password.PlaceholderText = configured ? "已保存密码（留空则保持不变）" : "输入应用专用密码";
        automatic.IsOn = dav.Automatic;
        automatic.IsEnabled = configured;
        sync.IsEnabled = configured || dav.Running;
        sync.Content = dav.Running ? "取消同步" : "立即同步";

        if (!configured)
        {
            davStatusTitle.Text = dav.Running ? dav.Status : "尚未配置 WebDAV 账号";
            davStatusDetail.Text = dav.Running ? "正在验证服务器连接…" : "填写服务器地址、用户名与应用密码后，点击“保存配置”即可启用。";
        }
        else
        {
            davStatusTitle.Text = dav.Status;
            davStatusDetail.Text = $"上次同步：{dav.LastSuccess}";
        }
        davProgress.IsActive = dav.Running;
        davProgress.Visibility = dav.Running ? Visibility.Visible : Visibility.Collapsed;

        notice.Message = localError ?? "";
        notice.IsOpen = !string.IsNullOrEmpty(localError);
        refreshing = false;
    }

    internal static Border Card(UIElement child) => new()
    {
        Padding = new Thickness(16),
        CornerRadius = new CornerRadius(10),
        Background = TryResource<Brush>("CardBackgroundFillColorDefaultBrush"),
        BorderBrush = TryResource<Brush>("CardStrokeColorDefaultBrush"),
        BorderThickness = new Thickness(1),
        Child = child
    };

    internal static TextBlock SecondaryText(string text) => new()
    {
        Text = text,
        FontSize = 12,
        TextWrapping = TextWrapping.Wrap,
        Foreground = TryResource<Brush>("TextFillColorSecondaryBrush")
    };

    internal static T? TryResource<T>(string key) where T : class =>
        Application.Current?.Resources.TryGetValue(key, out var value) == true ? value as T : null;

    public void Dispose()
    {
        if (disposed) return;
        Leave();
        disposed = true;
        lanPanel.Dispose();
        Content = null;
    }
}
