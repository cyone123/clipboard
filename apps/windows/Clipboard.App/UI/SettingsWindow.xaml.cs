using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Windows.Graphics;
using Windows.Storage.Pickers;

namespace Clip;

public sealed partial class SettingsWindow : Window
{
    private readonly HistoryService service;
    private readonly Func<AppSettings, Task> save;
    private bool dialogOpen;
    internal SettingsWindow(HistoryService service, Func<AppSettings, Task> save)
    {
        InitializeComponent(); this.service = service; this.save = save; Title = "Clip · 设置"; AppWindow.Resize(new SizeInt32(580, 820));
        var settings = service.Settings; Root.RequestedTheme = settings.Theme == "Dark" ? ElementTheme.Dark : settings.Theme == "Light" ? ElementTheme.Light : ElementTheme.Default;
        if (settings.VisualEffects && !new Windows.UI.ViewManagement.AccessibilitySettings().HighContrast) { SystemBackdrop = new DesktopAcrylicBackdrop(); Root.Background = null; }
        PausedToggle.IsOn = settings.Paused; EffectsToggle.IsOn = settings.VisualEffects;
        ThemeBox.SelectedIndex = settings.Theme == "Dark" ? 2 : settings.Theme == "Light" ? 1 : 0;
        HotkeyBox.ItemsSource = Enumerable.Range('A', 26).Select(c => ((char)c).ToString()).ToArray(); HotkeyBox.SelectedItem = settings.Hotkey;
        CountBox.Value = settings.HistoryLimit; BudgetBox.Value = settings.ImageBudgetMiB; SingleBox.Value = settings.SingleImageMiB; ExclusionsBox.Text = settings.Exclusions;
        _ = UpdateUsageAsync();
    }
    private async Task UpdateUsageAsync()
    {
        var stats = await Task.Run(() => service.Repository.Statistics());
        UsageText.Text = $"{stats.Total:N0} 条历史 · {stats.Favorites:N0} 条收藏\n图片 {stats.ImageBytes / 1048576d:0.#} MiB，其中收藏 {stats.FavoriteImageBytes / 1048576d:0.#} MiB";
    }
    private async void Save_Click(object sender, RoutedEventArgs e)
    {
        if (!double.IsFinite(CountBox.Value) || !double.IsFinite(BudgetBox.Value) || !double.IsFinite(SingleBox.Value)) { Show("请输入有效的容量数值。"); return; }
        SaveButton.IsEnabled = false;
        try
        {
            var value = service.Settings with
            {
                Paused = PausedToggle.IsOn,
                VisualEffects = EffectsToggle.IsOn,
                Theme = (ThemeBox.SelectedItem as ComboBoxItem)?.Tag?.ToString() ?? "System",
                Hotkey = HotkeyBox.SelectedItem?.ToString() ?? "V",
                HistoryLimit = (int)CountBox.Value,
                ImageBudgetMiB = (int)BudgetBox.Value,
                SingleImageMiB = (int)SingleBox.Value,
                Exclusions = ExclusionsBox.Text
            };
            await save(value); Close();
        }
        catch (HotkeyConflictException) { Show("这个快捷键已被其他应用占用，请更换。原快捷键保持可用。"); }
        catch (Exception ex) { Diagnostics.Log("settings-save", ex); Show("保存失败，请检查数据目录或磁盘空间。"); }
        finally { SaveButton.IsEnabled = true; }
    }
    private void Cancel_Click(object sender, RoutedEventArgs e) => Close();
    private void OpenData_Click(object sender, RoutedEventArgs e)
    {
        try { System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(HistoryRepository.DataDirectory) { UseShellExecute = true }); }
        catch (Exception ex) { Diagnostics.Log("open-directory", ex); Show("无法打开数据目录。"); }
    }
    private async void Clear_Click(object sender, RoutedEventArgs e)
    {
        if (dialogOpen) return; dialogOpen = true;
        try
        {
            var confirm = new ContentDialog { XamlRoot = Root.XamlRoot, Title = "清空全部历史？", Content = "这会删除本机所有历史和收藏及其图片文件，无法撤销。当前系统剪贴板不受影响。", PrimaryButtonText = "清空历史", CloseButtonText = "取消", DefaultButton = ContentDialogButton.Close };
            if (await confirm.ShowAsync() != ContentDialogResult.Primary) return;
            await service.MutateAsync(r => r.Delete()); await UpdateUsageAsync(); Show("历史和收藏已清空。");
        }
        catch (Exception ex) { Diagnostics.Log("clear", ex); Show("清空未能完成，请重试。"); }
        finally { dialogOpen = false; }
    }
    private async void Export_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            var picker = new FileSavePicker { SuggestedFileName = "Clip-diagnostics" }; picker.FileTypeChoices.Add("文本日志", new List<string> { ".txt" });
            WinRT.Interop.InitializeWithWindow.Initialize(picker, WinRT.Interop.WindowNative.GetWindowHandle(this));
            var file = await picker.PickSaveFileAsync(); if (file is null) return;
            var path = Path.Combine(HistoryRepository.DataDirectory, "diagnostics.log");
            var contents = File.Exists(path) ? await File.ReadAllTextAsync(path) : "No diagnostic events recorded.";
            await Windows.Storage.FileIO.WriteTextAsync(file, "Clip Windows MVP\n" + contents); Show("诊断日志已导出，不包含剪贴板正文或凭证。");
        }
        catch (Exception ex) { Diagnostics.Log("export-diagnostics", ex); Show("导出失败，请重试。"); }
    }
    private void Show(string text) { Notice.Message = text; Notice.IsOpen = true; }
}
internal sealed class HotkeyConflictException : Exception;
