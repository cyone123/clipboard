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
    private readonly CancellationTokenSource lifetime = new();
    private ContentDialog? activeDialog;
    private LanSettingsControl? lanControl;
    private IAsyncOperation<StorageFile>? pickerOperation;
    internal bool IsDisposed { get; private set; }
    internal WeakReference? LanControlReference => lanControl is null ? null : new(lanControl);
    internal bool HasModalOperation => activeDialog is not null || pickerOperation is not null;

    internal SettingsPage(HistoryService service, nint owner, Func<AppSettings, Task> save, Action close, Action modalEnded, LanManager? lan = null)
    {
        InitializeComponent();
        if (lan is not null) { lanControl = new LanSettingsControl(service, lan, ShowLanDialogAsync); LanSection.Children.Add(lanControl); }
        this.service = service; this.owner = owner; this.save = save; this.close = close; this.modalEnded = modalEnded;
        var settings = service.Settings;
        PausedToggle.IsOn = settings.Paused; EffectsToggle.IsOn = settings.VisualEffects;
        ThemeBox.SelectedIndex = settings.Theme == "Dark" ? 2 : settings.Theme == "Light" ? 1 : 0;
        HotkeyBox.ItemsSource = Enumerable.Range('A', 26).Select(c => ((char)c).ToString()).ToArray();
        HotkeyBox.SelectedItem = settings.Hotkey;
        foreach (var box in new[] { CollectHotkeyBox, NextHotkeyBox, BackHotkeyBox }) box.ItemsSource = HotkeyBox.ItemsSource;
        CollectHotkeyBox.SelectedItem = settings.CollectHotkey;
        NextHotkeyBox.SelectedItem = settings.NextHotkey;
        BackHotkeyBox.SelectedItem = settings.BackHotkey;
        QueueStartBehaviorBox.SelectedItem = QueueStartBehaviorBox.Items.Cast<ComboBoxItem>()
            .First(item => item.Tag?.ToString() == settings.QueueStartBehavior);
        AutoQueueIntervalBox.Value = settings.AutoQueueIntervalSeconds;
        QueueCollectionModeBox.SelectedIndex = settings.QueueCollectionMode == "Automatic" ? 1 : 0;
        CountBox.Value = settings.HistoryLimit; BudgetBox.Value = settings.ImageBudgetMiB;
        SingleBox.Value = settings.SingleImageMiB; ExclusionsBox.Text = settings.Exclusions;
        Loaded += Page_Loaded;
    }

    private async void Page_Loaded(object sender, RoutedEventArgs e)
    {
        Loaded -= Page_Loaded;
        if (IsDisposed) return;
        FocusBack();
        await UpdateUsageAsync();
    }

    internal void FocusBack() { if (!IsDisposed) BackButton.Focus(FocusState.Programmatic); }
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
        if (IsDisposed || service is not { } current) return;
        var token = lifetime.Token;
        try
        {
            var stats = await Task.Run(() => current.Repository.Statistics(), token);
            var queueStats = await Task.Run(() => current.Repository.QueueStatistics(), token);
            if (IsDisposed || token.IsCancellationRequested) return;
            UsageText.Text = $"{stats.Total:N0} 条历史 · {stats.Favorites:N0} 条收藏\n图片 {stats.ImageBytes / 1048576d:0.#} MiB，其中收藏 {stats.FavoriteImageBytes / 1048576d:0.#} MiB\n队列 {queueStats.Count:N0} 项 · 上一队列 {queueStats.PreviousCount:N0} 项\n当前及上一队列引用图片 {queueStats.ImageBytes / 1048576d:0.#} MiB（可能与历史共用）";
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception ex) { Diagnostics.Log("settings-usage", ex); Show("空间统计暂时不可用。"); }
    }

    private async void Save_Click(object sender, RoutedEventArgs e)
    {
        if (IsDisposed || service is not { } current || save is not { } saveSettings) return;
        if (!double.IsFinite(CountBox.Value) || !double.IsFinite(BudgetBox.Value) || !double.IsFinite(SingleBox.Value))
        { Show("请输入有效的容量数值。"); return; }
        var automatic = (QueueCollectionModeBox.SelectedItem as ComboBoxItem)?.Tag?.ToString() == "Automatic";
        if (automatic && (!double.IsFinite(AutoQueueIntervalBox.Value) || AutoQueueIntervalBox.Value < 1
            || AutoQueueIntervalBox.Value > 86400 || AutoQueueIntervalBox.Value != Math.Truncate(AutoQueueIntervalBox.Value)))
        { Show("自动收集间隔请输入 1 至 86400 的整数秒数。"); return; }
        SaveButton.IsEnabled = false;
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
                ImageBudgetMiB = (int)BudgetBox.Value,
                SingleImageMiB = (int)SingleBox.Value,
                Exclusions = ExclusionsBox.Text
            };
            if (value.HotkeyLetters.Distinct().Count() != 4) { Show("各项快捷键不能重复，请选择不同字母。"); return; }
            // An accepted save completes even if the popup is dismissed during disk I/O.
            await saveSettings(value);
            if (!IsDisposed) close?.Invoke();
        }
        catch (HotkeyConflictException) { Show("该快捷键已被其他应用占用，请更换。原快捷键仍然有效。"); }
        catch (Exception ex) { Diagnostics.Log("settings-save", ex); Show("保存失败，请检查数据目录或磁盘空间。"); }
        finally { if (!IsDisposed) SaveButton.IsEnabled = true; }
    }

    private async Task<ContentDialogResult> ShowLanDialogAsync(ContentDialog dialog)
    {
        if (IsDisposed || HasModalOperation) return ContentDialogResult.None;
        dialog.XamlRoot = Root.XamlRoot; activeDialog = dialog;
        try { return await dialog.ShowAsync(); }
        finally { dialog.Content = null; activeDialog = null; if (!IsDisposed) modalEnded?.Invoke(); }
    }

    private void Cancel_Click(object sender, RoutedEventArgs e) => close?.Invoke();
    private void OpenData_Click(object sender, RoutedEventArgs e)
    {
        if (IsDisposed) return;
        try { System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(HistoryRepository.DataDirectory) { UseShellExecute = true }); }
        catch (Exception ex) { Diagnostics.Log("open-directory", ex); Show("无法打开数据目录。"); }
    }

    private async void Clear_Click(object sender, RoutedEventArgs e)
    {
        if (IsDisposed || HasModalOperation || service is not { } current) return;
        var confirm = new ContentDialog
        {
            XamlRoot = Root.XamlRoot,
            Title = "清空全部历史？",
            Content = "将删除历史记录、收藏及不再引用的图片，并向可信设备传播已同步历史的删除，无法撤销。当前及上一队列快照和系统剪贴板内容会保留；如需移除队列内容，请单独清空队列。",
            PrimaryButtonText = "清空历史",
            CloseButtonText = "取消",
            DefaultButton = ContentDialogButton.Close
        };
        activeDialog = confirm;
        try
        {
            if (await confirm.ShowAsync() != ContentDialogResult.Primary || IsDisposed) return;
            await current.MutateAsync(r => r.Delete());
            if (IsDisposed) return;
            await UpdateUsageAsync(); Show("历史和收藏已清空。");
        }
        catch (Exception ex) { if (!IsDisposed) { Diagnostics.Log("clear", ex); Show("清空未能完成，请重试。"); } }
        finally
        {
            confirm.Content = null; activeDialog = null;
            if (!IsDisposed) modalEnded?.Invoke();
        }
    }

    private async void Export_Click(object sender, RoutedEventArgs e)
    {
        if (IsDisposed || HasModalOperation) return;
        try
        {
            var picker = new FileSavePicker { SuggestedFileName = "Clip-diagnostics" };
            picker.FileTypeChoices.Add("文本日志", new List<string> { ".txt" });
            WinRT.Interop.InitializeWithWindow.Initialize(picker, owner);
            pickerOperation = picker.PickSaveFileAsync();
            var file = await pickerOperation;
            if (file is null || IsDisposed) return;
            var path = Path.Combine(HistoryRepository.DataDirectory, "diagnostics.log");
            var contents = File.Exists(path) ? await File.ReadAllTextAsync(path, lifetime.Token) : "No diagnostic events recorded.";
            if (IsDisposed) return;
            await FileIO.WriteTextAsync(file, "Clip Windows MVP\n" + contents + "\nLAN status (no content/credentials/addresses):\n" + (service?.LanDiagnostic?.Invoke() ?? "unavailable"));
            Show("诊断日志已导出，不包含剪贴板正文或凭证。");
        }
        catch (OperationCanceledException) when (IsDisposed) { }
        catch (Exception ex) { if (!IsDisposed) { Diagnostics.Log("export-diagnostics", ex); Show("导出失败，请重试。"); } }
        finally { pickerOperation = null; if (!IsDisposed) modalEnded?.Invoke(); }
    }

    private void Show(string text) { if (!IsDisposed) { Notice.Message = text; Notice.IsOpen = true; } }

    public void Dispose()
    {
        if (IsDisposed) return;
        IsDisposed = true;
        Loaded -= Page_Loaded;
        lifetime.Cancel();
        lanControl?.Dispose(); lanControl = null;
        var dialog = activeDialog; activeDialog = null;
        try { dialog?.Hide(); } catch (Exception ex) { Diagnostics.Log("settings-dialog-close", ex); }
        try { pickerOperation?.Cancel(); } catch (Exception ex) { Diagnostics.Log("picker-cancel", ex); }
        pickerOperation = null;
        service = null; save = null; close = null; modalEnded = null;
        foreach (var box in new[] { HotkeyBox, CollectHotkeyBox, NextHotkeyBox, BackHotkeyBox }) box.ItemsSource = null;
        DataContext = null; Content = null;
        lifetime.Dispose();
    }
}

internal sealed class HotkeyConflictException : Exception;
