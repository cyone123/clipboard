using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Windows.Foundation;
using Windows.Storage;
using Windows.Storage.Pickers;

namespace Clip;

public sealed partial class SettingsPage : UserControl, IDisposable
{
    private HistoryService? service;
    private Func<AppSettings, Task>? save;
    private Action? close;
    private Action? modalEnded;
    private readonly nint owner;
    private CancellationTokenSource? visit;
    private bool saving;
    private ContentDialog? activeDialog;
    private LanSettingsControl? lanControl;
    private SyncSettingsControl? syncControl;
    private readonly ImageOcrService? ocr;
    private IAsyncOperation<StorageFile>? pickerOperation;
    private bool pickingTransferDirectory;
    internal bool IsDisposed { get; private set; }
    internal bool IsActive => visit is not null;
    internal Task UsageRefresh { get; private set; } = Task.CompletedTask;
    internal WeakReference? LanControlReference => syncControl?.LanControlReference ?? (lanControl is null ? null : new(lanControl));
    internal bool HasPendingOperation => saving || HasModalOperation || syncControl?.HasPendingOperation == true || lanControl?.HasPendingOperation == true;
    internal bool HasModalOperation => activeDialog is not null || pickerOperation is not null || pickingTransferDirectory;

    internal SettingsPage(HistoryService service, nint owner, Func<AppSettings, Task> save, Action close, Action modalEnded, LanManager? lan = null, WebDavManager? webdav = null, ImageOcrService? ocr = null)
    {
        InitializeComponent();
        this.ocr = ocr;
        if (ocr is null) OcrSettings.Visibility = Visibility.Collapsed;
        else ocr.Changed += UpdateOcrStatus;
        if (lan is not null && webdav is not null) { syncControl=new(service,lan,webdav,ShowLanDialogAsync); LanSection.Children.Add(syncControl); }
        else if (lan is not null) { lanControl = new LanSettingsControl(service, lan, ShowLanDialogAsync); LanSection.Children.Add(lanControl); }
        this.service = service; this.owner = owner; this.save = save; this.close = close; this.modalEnded = modalEnded;
        if (lan is not null)
        {
            var path = new TextBlock { Text = lan.Files.DefaultDirectory, TextWrapping = TextWrapping.Wrap };
            var choose = new Button { Content = "更改默认保存目录…" };
            choose.Click += async (_, _) =>
            {
                if (pickingTransferDirectory || visit is not { } session) return;
                pickingTransferDirectory = true;
                try
                {
                    if (await MainWindow.PickTransferFolder(owner) is { } folder && visit == session)
                        path.Text = lan.Files.DefaultDirectory = folder;
                }
                catch (Exception) { Show("无法更改接收文件默认保存目录。"); }
                finally { pickingTransferDirectory = false; this.modalEnded?.Invoke(); }
            };
            LanSection.Children.Add(new TextBlock { Text = "接收文件默认保存目录" });
            LanSection.Children.Add(path);
            LanSection.Children.Add(choose);
        }
        HotkeyBox.ItemsSource = Enumerable.Range('A', 26).Select(c => ((char)c).ToString()).ToArray();
        foreach (var box in new[] { CollectHotkeyBox, NextHotkeyBox, BackHotkeyBox }) box.ItemsSource = HotkeyBox.ItemsSource;
        Loaded += Page_Loaded;
    }

    internal void Enter()
    {
        ObjectDisposedException.ThrowIf(IsDisposed, this);
        if (IsActive) return;
        visit = new();
        var settings = service!.Settings;
        PausedToggle.IsOn = settings.Paused; EffectsToggle.IsOn = settings.VisualEffects;
        PasteImagesAsFilesToggle.IsOn = settings.PasteImagesAsFiles;
        CaptureFilesToggle.IsOn = settings.CaptureFiles;
        OcrToggle.IsOn = settings.OcrEnabled;
        UpdateOcrStatus();
        ThemeBox.SelectedIndex = settings.Theme == "Dark" ? 2 : settings.Theme == "Light" ? 1 : 0;
        HotkeyBox.SelectedItem = settings.Hotkey;
        CollectHotkeyBox.SelectedItem = settings.CollectHotkey;
        NextHotkeyBox.SelectedItem = settings.NextHotkey;
        BackHotkeyBox.SelectedItem = settings.BackHotkey;
        QueueStartBehaviorBox.SelectedItem = QueueStartBehaviorBox.Items.Cast<ComboBoxItem>()
            .First(item => item.Tag?.ToString() == settings.QueueStartBehavior);
        AutoQueueIntervalBox.Value = settings.AutoQueueIntervalSeconds;
        QueueCollectionModeBox.SelectedIndex = settings.QueueCollectionMode == "Automatic" ? 1 : 0;
        CountBox.Value = settings.HistoryLimit; BudgetBox.Value = settings.ImageBudgetMiB;
        RetentionDaysBox.Value = settings.HistoryRetentionDays == 0 ? 30 : settings.HistoryRetentionDays;
        RetentionBox.SelectedIndex = settings.HistoryRetentionDays switch { 0 => 0, 7 => 1, 30 => 2, _ => 3 };
        SingleBox.Value = settings.SingleImageMiB; ExclusionsBox.Text = settings.Exclusions;
        Notice.IsOpen = false;
        SaveButton.IsEnabled = !saving;
        UsageText.Text = "正在读取空间统计…";
        lanControl?.Enter();
        syncControl?.Enter();
        UsageRefresh = UpdateUsageAsync();
    }

    private void Page_Loaded(object sender, RoutedEventArgs e) => FocusBack();
    private void UpdateOcrStatus()
    {
        if (!IsActive || ocr is null) return;
        OcrStatus.Text = ocr.Availability switch
        {
            OcrAvailability.Preparing => $"正在准备 OCR 模型 · {ocr.Percent}%",
            OcrAvailability.Ready => "可从图片历史菜单离线识别文字，结果会保存在本机。",
            OcrAvailability.Failed => "模型下载或校验失败，请检查网络和磁盘空间后重试。",
            _ => "首次保存为开启时下载约 22.5 MB 的模型，随后可离线识别。"
        };
        OcrProgress.Value = ocr.Percent;
        OcrProgress.Visibility = ocr.Availability == OcrAvailability.Preparing ? Visibility.Visible : Visibility.Collapsed;
        OcrRetry.Visibility = ocr.Availability == OcrAvailability.Failed ? Visibility.Visible : Visibility.Collapsed;
    }
    private void OcrRetry_Click(object sender, RoutedEventArgs e) => ocr?.Retry();

    private bool Current(CancellationToken token) => !IsDisposed && visit?.Token == token && !token.IsCancellationRequested;
    internal void FocusBack() { if (IsActive) BackButton.Focus(FocusState.Programmatic); }
    private void Retention_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (RetentionDaysBox is not null)
            RetentionDaysBox.Visibility = RetentionBox.SelectedIndex == 3 ? Visibility.Visible : Visibility.Collapsed;
    }
    private void QueueCollectionMode_Changed(object sender, SelectionChangedEventArgs e)
    {
        var automatic = (QueueCollectionModeBox.SelectedItem as ComboBoxItem)?.Tag?.ToString() == "Automatic";
        if (AutoQueueIntervalBox is not null) AutoQueueIntervalBox.Visibility = automatic ? Visibility.Visible : Visibility.Collapsed;
        if (QueueStartBehaviorBox is not null) QueueStartBehaviorBox.Visibility = automatic ? Visibility.Collapsed : Visibility.Visible;
        if (ManualQueueHelp is not null) ManualQueueHelp.Visibility = automatic ? Visibility.Collapsed : Visibility.Visible;
        if (AutomaticQueueHelp is not null) AutomaticQueueHelp.Visibility = automatic ? Visibility.Visible : Visibility.Collapsed;
    }

    private async Task UpdateUsageAsync()
    {
        if (visit is not { } session || service is not { } current) return;
        var token = session.Token;
        try
        {
            var stats = await Task.Run(() => current.Repository.Statistics(), token);
            var queueStats = await Task.Run(() => current.Repository.QueueStatistics(), token);
            if (!Current(token)) return;
            UsageText.Text = $"{stats.Total:N0} 条历史 · {stats.Favorites:N0} 条收藏\n图片 {stats.ImageBytes / 1048576d:0.#} MiB，其中收藏 {stats.FavoriteImageBytes / 1048576d:0.#} MiB\n队列 {queueStats.Count:N0} 项 · 上一队列 {queueStats.PreviousCount:N0} 项\n当前及上一队列引用图片 {queueStats.ImageBytes / 1048576d:0.#} MiB（可能与历史共用）";
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception ex) { Diagnostics.Log("settings-usage", ex); if (Current(token)) Show("空间统计暂时不可用。"); }
    }

    private async void Save_Click(object sender, RoutedEventArgs e) => await SaveAsync();
    private async Task SaveAsync()
    {
        if (visit is not { } session || saving || service is not { } current || save is not { } saveSettings) return;
        var token = session.Token;
        if (!double.IsFinite(CountBox.Value) || !double.IsFinite(BudgetBox.Value) || !double.IsFinite(SingleBox.Value))
        { Show("请输入有效的容量数值。"); return; }
        var retention = RetentionBox.SelectedIndex switch { 1 => 7, 2 => 30, 3 => RetentionDaysBox.Value, _ => 0 };
        if (!double.IsFinite(retention) || retention < 0 || retention > AppSettings.MaxHistoryRetentionDays
            || retention != Math.Truncate(retention) || (RetentionBox.SelectedIndex == 3 && retention == 0))
        { Show($"自定义保留天数请输入 1 至 {AppSettings.MaxHistoryRetentionDays} 的整数。"); return; }
        var automatic = (QueueCollectionModeBox.SelectedItem as ComboBoxItem)?.Tag?.ToString() == "Automatic";
        if (automatic && (!double.IsFinite(AutoQueueIntervalBox.Value) || AutoQueueIntervalBox.Value < 1
            || AutoQueueIntervalBox.Value > 86400 || AutoQueueIntervalBox.Value != Math.Truncate(AutoQueueIntervalBox.Value)))
        { Show("自动收集间隔请输入 1 至 86400 的整数秒数。"); return; }
        saving = true; SaveButton.IsEnabled = false;
        try
        {
            var value = current.Settings with
            {
                Paused = PausedToggle.IsOn,
                VisualEffects = EffectsToggle.IsOn,
                Theme = (ThemeBox.SelectedItem as ComboBoxItem)?.Tag?.ToString() ?? "System",
                Hotkey = HotkeyBox.SelectedItem?.ToString() ?? "V",
                CollectHotkey = CollectHotkeyBox.SelectedItem?.ToString() ?? "Q",
                NextHotkey = NextHotkeyBox.SelectedItem?.ToString() ?? "J",
                BackHotkey = BackHotkeyBox.SelectedItem?.ToString() ?? "K",
                QueueStartBehavior = (QueueStartBehaviorBox.SelectedItem as ComboBoxItem)?.Tag?.ToString() ?? "Auto",
                QueueCollectionMode = automatic ? "Automatic" : "Manual",
                AutoQueueIntervalSeconds = double.IsFinite(AutoQueueIntervalBox.Value) ? (int)AutoQueueIntervalBox.Value : current.Settings.AutoQueueIntervalSeconds,
                HistoryLimit = (int)CountBox.Value,
                HistoryRetentionDays = (int)retention,
                PasteImagesAsFiles = PasteImagesAsFilesToggle.IsOn,
                CaptureFiles = CaptureFilesToggle.IsOn,
                OcrEnabled = OcrToggle.IsOn,
                ImageBudgetMiB = (int)BudgetBox.Value,
                SingleImageMiB = (int)SingleBox.Value,
                Exclusions = ExclusionsBox.Text
            };
            if (value.HotkeyLetters.Distinct().Count() != 4) { Show("各项快捷键不能重复，请选择不同字母。"); return; }
            // An accepted save completes even if the popup is dismissed during disk I/O.
            var enablingOcr = value.OcrEnabled && !current.Settings.OcrEnabled;
            await saveSettings(value);
            if (Current(token) && !enablingOcr) close?.Invoke();
        }
        catch (HotkeyConflictException) { if (Current(token)) Show("该快捷键已被其他应用占用，请更换。原快捷键仍然有效。"); }
        catch (Exception ex) { Diagnostics.Log("settings-save", ex); if (Current(token)) Show("保存失败，请检查数据目录或磁盘空间。"); }
        finally { saving = false; if (IsActive) SaveButton.IsEnabled = true; }
    }

    private async Task<ContentDialogResult> ShowLanDialogAsync(ConfirmationDialog dialog)
    {
        if (visit is not { } session || HasModalOperation) return ContentDialogResult.None;
        var token = session.Token;
        dialog.XamlRoot = Root.XamlRoot; activeDialog = dialog;
        try { return await dialog.ShowConfirmationAsync(); }
        finally { dialog.Content = null; if (ReferenceEquals(activeDialog, dialog)) activeDialog = null; if (Current(token)) modalEnded?.Invoke(); }
    }

    private void Cancel_Click(object sender, RoutedEventArgs e) { if (IsActive) close?.Invoke(); }
    private void OpenData_Click(object sender, RoutedEventArgs e)
    {
        if (!IsActive) return;
        try { System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(HistoryRepository.DataDirectory) { UseShellExecute = true }); }
        catch (Exception ex) { Diagnostics.Log("open-directory", ex); Show("无法打开数据目录。"); }
    }

    private async void Clear_Click(object sender, RoutedEventArgs e)
    {
        if (visit is not { } session || HasModalOperation || service is not { } current) return;
        var token = session.Token;
        var confirm = new ConfirmationDialog
        {
            XamlRoot = Root.XamlRoot,
            Title = "清空全部历史？",
            Content = "将删除历史记录、收藏及不再引用的图片，并向可信设备传播已同步历史的删除，无法撤销。当前及上一队列快照和系统剪贴板内容会保留；如需移除队列内容，请单独清空队列。",
            PrimaryButtonText = "清空历史",
            CloseButtonText = "取消",
            DefaultButton = ContentDialogButton.Close,
            DestructiveButton = ContentDialogButton.Primary
        };
        activeDialog = confirm;
        try
        {
            if (await confirm.ShowConfirmationAsync() != ContentDialogResult.Primary || !Current(token)) return;
            await current.MutateAsync(r => r.Delete());
            if (!Current(token)) return;
            await UpdateUsageAsync(); if (Current(token)) Show("历史和收藏已清空。");
        }
        catch (Exception ex) { if (Current(token)) { Diagnostics.Log("clear", ex); Show("清空未能完成，请重试。"); } }
        finally
        {
            confirm.Content = null; if (ReferenceEquals(activeDialog, confirm)) activeDialog = null;
            if (Current(token)) modalEnded?.Invoke();
        }
    }

    private async void Export_Click(object sender, RoutedEventArgs e)
    {
        if (visit is not { } session || HasModalOperation) return;
        var token = session.Token;
        IAsyncOperation<StorageFile>? operation = null;
        try
        {
            var picker = new FileSavePicker { SuggestedFileName = "Clip-diagnostics" };
            picker.FileTypeChoices.Add("文本日志", new List<string> { ".txt" });
            WinRT.Interop.InitializeWithWindow.Initialize(picker, owner);
            pickerOperation = operation = picker.PickSaveFileAsync();
            var file = await operation;
            if (file is null || !Current(token)) return;
            var path = Path.Combine(HistoryRepository.DataDirectory, "diagnostics.log");
            var contents = File.Exists(path) ? await File.ReadAllTextAsync(path, token) : "No diagnostic events recorded.";
            if (!Current(token)) return;
            await FileIO.WriteTextAsync(file, "Clip Windows\n" + contents + "\nSync status (no content/credentials/addresses):\n" + (service?.LanDiagnostic?.Invoke() ?? "unavailable"));
            if (Current(token)) Show("诊断日志已导出，不包含剪贴板正文或凭证。");
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception ex) { if (Current(token)) { Diagnostics.Log("export-diagnostics", ex); Show("导出失败，请重试。"); } }
        finally { if (ReferenceEquals(pickerOperation, operation)) pickerOperation = null; if (Current(token)) modalEnded?.Invoke(); }
    }

    private void Show(string text) { if (IsActive) { Notice.Message = text; Notice.IsOpen = true; } }

    internal void Leave()
    {
        if (visit is not { } session) return;
        visit = null;
        session.Cancel(); session.Dispose();
        lanControl?.Leave();
        syncControl?.Leave();
        var dialog = activeDialog; activeDialog = null;
        try { dialog?.Hide(); } catch (Exception ex) { Diagnostics.Log("settings-dialog-close", ex); }
        try { pickerOperation?.Cancel(); } catch (Exception ex) { Diagnostics.Log("picker-cancel", ex); }
        pickerOperation = null;
    }

    public void Dispose()
    {
        if (IsDisposed) return;
        Leave(); IsDisposed = true;
        if (ocr is not null) ocr.Changed -= UpdateOcrStatus;
        Loaded -= Page_Loaded;
        lanControl?.Dispose(); lanControl = null;
        syncControl?.Dispose(); syncControl = null;
        service = null; save = null; close = null; modalEnded = null;
        foreach (var box in new[] { HotkeyBox, CollectHotkeyBox, NextHotkeyBox, BackHotkeyBox }) box.ItemsSource = null;
        DataContext = null; Content = null;
    }
}

internal sealed class HotkeyConflictException : Exception;
