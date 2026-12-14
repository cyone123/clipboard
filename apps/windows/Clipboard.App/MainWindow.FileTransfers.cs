
using Clip.Lan;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Windows.Storage.Pickers;

namespace Clip;

public sealed partial class MainWindow
{
    private string? trayInvite => runtime.TrayInvite;
    private bool pickingTransferFolder;

    private void UpdateTransfers()
    {
        if (quitting || lan is null) return;
        var ids = lan.Files.Rows.Where(x => x.Recipient == lan.Files.LocalId && x.State == "pending")
            .Select(x => x.File.Id).Concat(lan.Files.Batch.Rows.Where(x=>x.Recipient==lan.Files.LocalId&&x.State=="pending").Select(x=>x.Task.Id)).ToArray();
        TransferIndicator.Visibility = ids.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
        AutomationProperties.SetName(TransferButton, ids.Length == 0 ? "传输" : "传输，有待接受的文件");

    }

    private async void SendFile_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not MenuFlyoutItem { Tag: HistorySummary summary } || dialogOpen) return;
        using var operation = TrackUiOperation();
        var item = await LoadItemAsync(summary.Id);
        if (item?.Text is not { Length: > 0 } path) { ShowStatus("该文件记录已不存在。"); return; }
        try
        {
            if (path.Contains('\n') || Directory.Exists(path) || new FileInfo(path).Length > FileTransfers.Limit)
                await SendBatch(path.Split('\n',StringSplitOptions.RemoveEmptyEntries));
            else await SendFile(path);
        }
        catch(Exception error) when(error is IOException or UnauthorizedAccessException) { ShowStatus("来源已删除或无法读取，请重新选择。"); }
    }

    private async Task SendFile(string path, string? preferred = null)
    {
        if (dialogOpen || quitting) return;
        if (lan is null || !lan.Enabled) { ShowStatus("请先在设置中开启 LAN 并配对设备。"); OpenSettings(); return; }
        var files = lan.Files;
        var peers = files.Peers;
        if (peers.Count == 0) { ShowStatus("请先在设置中配对设备。"); OpenSettings(); return; }
        dialogOpen = true;
        FileStream? source = null;
        try
        {
            source = await Task.Run(() => files.OpenSource(path));
            var choices = new ComboBox { Header = "选择接收设备", HorizontalAlignment = HorizontalAlignment.Stretch };
            foreach (var peer in peers)
                choices.Items.Add(new ComboBoxItem { Content = files.PeerLabel(peer), Tag = peer, IsEnabled = !files.Legacy(peer) });
            choices.SelectedItem = choices.Items.OfType<ComboBoxItem>().FirstOrDefault(i => i.IsEnabled && ((TrustedPeer)i.Tag).Hello.DeviceId == preferred)
                ?? choices.Items.OfType<ComboBoxItem>().FirstOrDefault(i => i.IsEnabled);
            var dialog = TransferDialog("发送到设备", "取消");
            dialog.Content = new StackPanel { Spacing = 12, Children = { TransferText(Path.GetFileName(path)), TransferText(FileSize(source.Length)), choices } };
            dialog.PrimaryButtonText = "发送";
            dialog.IsPrimaryButtonEnabled = choices.SelectedItem is not null;
            choices.SelectionChanged += (_, _) => dialog.IsPrimaryButtonEnabled = choices.SelectedItem is ComboBoxItem { IsEnabled: true };
            if (await ShowDialogAsync(dialog) != ContentDialogResult.Primary || choices.SelectedItem is not ComboBoxItem { Tag: TrustedPeer target }) return;
            files.Offer(path, source, target);
            source = null;
            ShowStatus("文件邀请已创建，可在「传输」查看。");
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException)
        {
            ShowStatus(Directory.Exists(path) ? "首版仅支持发送单个文件。" :
                source is null ? "无法读取源文件，文件可能已移动、被占用或超过 1 GiB。" : "无法创建文件邀请，请检查 LAN 连接。");
        }
        finally { source?.Dispose(); dialogOpen = false; }
    }

    private void Transfer_Click(object sender, RoutedEventArgs e) => OpenTransferPanel();
    internal void OpenTransferPanel(bool fromNotice = false)
    {
        if (quitting || dialogOpen) return;
        if (!AppWindow.IsVisible || !host.IsPanelForeground) ShowPanel();
        _ = ShowTransfers(fromNotice ? trayInvite : null);
    }

    private async Task ShowTransfers(string? selected)
    {
        if (dialogOpen || lan is null) return;
        var files = lan.Files;
        dialogOpen = true;
        bool composeBatch = false;
        BatchStatus? batchRetry = null;
        Action? refreshBatch = null;
        string? retry = null;
        string? peer = null;
        var dialog = TransferDialog("传输", "关闭");
        var list = new StackPanel { Spacing = 6 };
        var empty = TransferText("");
        var overview = new StackPanel { Spacing = 8, Children = { empty, new ScrollViewer { MaxHeight = 340, Content = list } } };
        var addBatch = new Button { Content = "添加文件或文件夹…" };
        addBatch.Click += (_,_) => { composeBatch = true; dialog.Hide(); };
        overview.Children.Insert(0,addBatch);
        TransferListRow[] displayed = [];
        Func<Task>? primary = null;
        Func<Task>? secondary = null;
        TextBlock? error = null;
        var busy = false;
        var timer = DispatcherQueue.CreateTimer();
        timer.Interval = TimeSpan.FromMilliseconds(600);
        timer.Tick += (_, _) => Refresh();

        void Refresh()
        {
            refreshBatch?.Invoke();
            if (!ReferenceEquals(dialog.Content, overview)) return;
            var rows = files.Rows;
            var names = files.Peers.ToDictionary(x => x.Hello.DeviceId, x => x.Hello.Name);
            var entries = rows.Select(row =>
            {
                var other = row.Sender == files.LocalId ? row.Recipient : row.Sender;
                var name = files.Saved(row.File.Id) is { } path ? Path.GetFileName(path) : row.File.Name;
                return new TransferListRow(row.File.Id, $"{name}\n{names.GetValueOrDefault(other, "设备")} · {TransferState(row, files)}");
            }).Concat(files.Batch.Rows.Select(row=>new TransferListRow(row.Task.Id,$"{string.Join("、",row.Task.Roots.Take(3))}\n{row.Task.Files} 文件 · {row.Task.Directories} 目录 · {BatchState(row.State)}"))).ToArray();
            empty.Visibility = (rows.Length == 0 && files.Batch.Rows.Length == 0) || !lan.Enabled ? Visibility.Visible : Visibility.Collapsed;
            empty.Text = lan.Enabled ? "暂无文件传输。" : "请在设置中开启 LAN 以收发文件。";
            if (entries.SequenceEqual(displayed)) return;
            displayed = entries;
            list.Children.Clear();
            foreach (var entry in entries)
            {
                var button = new Button
                {
                    Content = TransferText(entry.Label),
                    HorizontalAlignment = HorizontalAlignment.Stretch,
                    HorizontalContentAlignment = HorizontalAlignment.Left
                };
                button.Click += (_, _) => ShowDetails(entry.Id);
                list.Children.Add(button);
            }
        }

        void ShowList()
        {
            refreshBatch = null;
            primary = secondary = null;
            error = null;
            dialog.Title = TransferText("传输");
            dialog.CloseButtonText = "关闭";
            dialog.PrimaryButtonText = dialog.SecondaryButtonText = "";
            dialog.Content = overview;
            Refresh();
        }

        async void ShowDetails(string id)
        {
            if (files.Batch.Rows.FirstOrDefault(x=>x.Task.Id==id) is { } batch)
            {
                SetBusy(true);
                try
                {
                    await files.Batch.Load(batch);
                    var content = new StackPanel { Spacing = 8, Width = 360 };
                    var summaryText = TransferText("");
                    // Reserve the summary space so changing file names and counters cannot resize the dialog.
                    summaryText.Height = 80;
                    summaryText.LineHeight = 20;
                    summaryText.MaxLines = 4;
                    summaryText.TextTrimming = TextTrimming.CharacterEllipsis;
                    content.Children.Add(summaryText);
                    var detailItems = files.Batch.Items(id);
                    var itemsById = detailItems.ToDictionary(item => item.Id);
                    var detailRows = detailItems.Select(item => new BatchTransferDetailRow(item)).ToArray();
                    var itemList = new ListView
                    {
                        Height = 230,
                        SelectionMode = ListViewSelectionMode.None,
                        ItemTemplate = (DataTemplate)Root.Resources["BatchTransferDetailTemplate"],
                        ItemContainerStyle = (Style)Root.Resources["BatchTransferDetailItemStyle"],
                        ItemsSource = detailRows
                    };
                    content.Children.Add(itemList);
                    void UpdateBatchDetails()
                    {
                        var current = files.Batch.Rows.FirstOrDefault(row => row.Task.Id == id) ?? batch;
                        var results = files.Batch.Details(id);
                        var byId = results.ToDictionary(result => result.Id);
                        var currentFiles = results.Where(result => result.State == "transferring")
                            .Select(result => itemsById[result.Id].Path);
                        var summary = $"{batch.Task.Files} 文件 · {batch.Task.Directories} 目录 · {BatchState(current.State)}\n已保存 {results.Count(result => result.State == "saved")} / {batch.Task.Count} 项 · {FileSize(results.Sum(result => result.Bytes))}{(batch.Task.UnknownFiles > 0 ? " + 未知总量" : $" / {FileSize(batch.Task.KnownBytes)}")} · {FileSize((long)files.Batch.Speed(id))}/s\n{string.Join("、", currentFiles)}";
                        if (summaryText.Text != summary)
                        {
                            summaryText.Text = summary;
                            ToolTipService.SetToolTip(summaryText, summary);
                        }
                        // The manifest is frozen: keep its rows and containers, updating only changed labels.
                        foreach (var row in detailRows) row.Update(byId.GetValueOrDefault(row.Id));
                    }
                    refreshBatch=UpdateBatchDetails; UpdateBatchDetails();
                    dialog.Title=TransferText("批量传输明细"); dialog.CloseButtonText="返回";
                    dialog.Content=new ScrollViewer{MaxHeight=400,Content=content};
                    primary=secondary=null; dialog.PrimaryButtonText=dialog.SecondaryButtonText="";
                    error=TransferText(""); content.Children.Add(error);
                    if(batch.Recipient==files.LocalId && batch.State=="pending")
                    {
                        var folder=files.DefaultDirectory; var label=TransferText(folder); content.Children.Add(label);
                        var change=new Button{Content="更改本次目录…"}; content.Children.Add(change);
                        change.Click+=async (_,_)=> { if(await PickTransferFolder(host.Hwnd) is {} chosen) label.Text=folder=chosen; };
                        dialog.PrimaryButtonText="接受"; dialog.SecondaryButtonText="拒绝";
                        primary=()=> { if(folder==files.InitialDirectory) Directory.CreateDirectory(folder); _ = new BatchFolder(folder,files.Batch.Items(id)); _=ObserveTransfer(files.Batch.Decide(batch,"accept",folder)); return Task.CompletedTask; };
                        secondary=()=>files.Batch.Decide(batch,"reject");
                    }
                    else if(!BatchContract.Terminal(batch.State)) { dialog.PrimaryButtonText="取消传输"; primary=()=>files.Batch.Decide(batch,"cancel"); }
                    else if(batch.Sender==files.LocalId && batch.State!="saved") { dialog.PrimaryButtonText="重试失败项";primary=()=> { batchRetry=batch;dialog.Hide();return Task.CompletedTask; }; }
                }
                catch(Exception ex) { ShowStatus(ex.Message); ShowList(); }
                finally { SetBusy(false); }
                return;
            }
            var row = files.Rows.FirstOrDefault(x => x.File.Id == id);
            if (row is null) { ShowList(); return; }
            var incoming = row.Recipient == files.LocalId;
            var other = incoming ? row.Sender : row.Recipient;
            var details = new StackPanel { Spacing = 10 };
            details.Children.Add(TransferText($"{(incoming ? "来自" : "发给")} {files.Name(other)} · {FileSize(row.File.Size)}"));
            details.Children.Add(TransferText(TransferState(row, files)));
            dialog.Title = TransferText(row.File.Name);
            dialog.CloseButtonText = "返回";
            dialog.Content = details;
            error = TransferText("");

            if (incoming && row.State == "pending" && lan.Enabled)
            {
                var folder = files.DefaultDirectory;
                var folderText = TransferText(folder);
                var change = new Button { Content = "更改…" };
                change.Click += async (_, _) =>
                {
                    SetBusy(true);
                    change.IsEnabled = false;
                    pickingTransferFolder = true;
                    try { if (await PickTransferFolder(host.Hwnd) is { } path) folderText.Text = folder = path; }
                    catch (Exception) { if (error is not null) error.Text = "无法打开目录选择器。"; }
                    finally { pickingTransferFolder = false; change.IsEnabled = true; SetBusy(false); }
                };
                details.Children.Add(TransferText("本次保存到"));
                details.Children.Add(folderText);
                details.Children.Add(change);
                dialog.PrimaryButtonText = "接受";
                dialog.SecondaryButtonText = "拒绝";
                primary = async () =>
                {
                    if (folder == files.InitialDirectory) Directory.CreateDirectory(folder);
                    var operation = files.Decide(row, "accept", folder);
                    if (operation.IsCompleted) await operation;
                    else _ = ObserveTransfer(operation);
                };
                secondary = () => files.Decide(row, "reject");
            }
            else if (files.Saved(row.File.Id) is { } saved)
            {
                dialog.PrimaryButtonText = "打开文件";
                details.Children.Add(TransferText(saved));
                primary = async () =>
                {
                    var file = await Windows.Storage.StorageFile.GetFileFromPathAsync(saved);
                    await Windows.System.Launcher.LaunchFileAsync(file);
                };
            }
            else if (!FileTransfers.Terminal(row.State) && lan.Enabled)
            {
                dialog.PrimaryButtonText = "取消传输";
                primary = () => files.Decide(row, "cancel");
            }
            else if (!incoming && row.State != "saved" && files.Source(row.File.Id) is { } path)
            {
                dialog.PrimaryButtonText = "重试";
                primary = () => { retry = path; peer = other; return Task.CompletedTask; };
            }
            details.Children.Add(error);
        }

        void SetBusy(bool value)
        {
            busy = value;
            dialog.IsPrimaryButtonEnabled = dialog.IsSecondaryButtonEnabled = !value;
        }

        async Task RunAction(Func<Task>? action, ContentDialogButtonClickEventArgs args)
        {
            if (action is null || busy) { args.Cancel = true; return; }
            using var operation = TrackUiOperation();
            var deferral = args.GetDeferral();
            SetBusy(true);
            try
            {
                await action();
                if (retry is not null) return;
                args.Cancel = true;
                ShowList();
            }
            catch (Exception ex)
            {
                args.Cancel = true;
                Diagnostics.Log("transfer action", ex);
                if (error is not null) error.Text = "无法完成操作。请检查邀请状态、连接和保存目录。";
            }
            finally { SetBusy(false); deferral.Complete(); }
        }

        dialog.PrimaryButtonClick += async (_, args) => await RunAction(primary, args);
        dialog.SecondaryButtonClick += async (_, args) => await RunAction(secondary, args);
        dialog.CloseButtonClick += (_, args) =>
        {
            if (busy) args.Cancel = true;
            else if (!ReferenceEquals(dialog.Content, overview)) { args.Cancel = true; ShowList(); }
        };
        try
        {
            ShowList();
            if (selected is not null) ShowDetails(selected);
            timer.Start();
            await ShowDialogAsync(dialog);
        }
        catch (Exception ex)
        {
            Diagnostics.Log("transfer panel", ex);
            ShowStatus("无法操作文件传输，请稍后重试。");
        }
        finally { timer.Stop(); refreshBatch = null; dialogOpen = false; }
        if(batchRetry is not null) { await RetryBatch(batchRetry); return; }
        if(composeBatch) { await SendBatch([]); return; }
        if (retry is not null) DispatcherQueue.TryEnqueue(async () => await SendFile(retry, peer));
    }

    private sealed record TransferListRow(string Id, string Label);

    private async Task ObserveTransfer(Task operation)
    {
        try { await operation; }
        catch (Exception) { ShowStatus("文件传输已中断，可由发送方重试。"); }
    }

    internal static async Task<string?> PickTransferFolder(nint window)
    {
        var picker = new FolderPicker();
        picker.FileTypeFilter.Add("*");
        WinRT.Interop.InitializeWithWindow.Initialize(picker, window);
        return (await picker.PickSingleFolderAsync())?.Path;
    }

    private ContentDialog TransferDialog(string title, string close) => new()
    {
        XamlRoot = Root.XamlRoot, Title = TransferText(title), CloseButtonText = close
    };

    private static TextBlock TransferText(string text) => new() { Text = text, TextWrapping = TextWrapping.Wrap };
    private static string FileSize(long? bytes) => bytes switch
    {
        null => "大小未知",
        < 1024 => $"{bytes:N0} B",
        < 1048576 => $"{bytes / 1024d:0.#} KiB",
        _ => $"{bytes / 1048576d:0.##} MiB"
    };

    private static string TransferState(FileTransferInfo row, LanFileTransferManager files) => row.State switch
    {
        "pending" => row.Recipient == files.LocalId ? "待接受" : files.WaitingForPeer(row) ? "等待设备连接" : "等待对方接受",
        "accepted" => "已接受，等待传输",
        "transferring" or "delivered" => $"传输中 · {FileSize(row.Bytes)}{(row.File.Size is { } size ? $" / {FileSize(size)}" : "")}",
        "saved" => row.Recipient == files.LocalId ? "已保存" : "对方已保存",
        "rejected" => "已拒绝",
        "cancelled" => "已取消",
        "expired" => "邀请已过期",
        _ => "传输失败"
    };
}
