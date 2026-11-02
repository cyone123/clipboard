using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Windows.Graphics;

namespace Clip;

public sealed partial class MainWindow : Window
{
    private readonly Native host;
    private readonly ClipboardAccess clipboard;
    private readonly HistoryService service;
    public MainWindow()
    {
        InitializeComponent();
        Title = "Clip";
        SystemBackdrop = new DesktopAcrylicBackdrop();
        AppWindow.Resize(new SizeInt32(480, 640));
        host = new Native(this);
        clipboard = new ClipboardAccess(host.Hwnd);
        service = new HistoryService(clipboard, new HistoryRepository());
        host.ClipboardChanged += async () => await service.CaptureAsync();
        service.Changed += async () => await RefreshAsync();
        _ = RefreshAsync();
        AppWindow.Closing += (_, e) => { e.Cancel = true; AppWindow.Hide(); };
    }
    private async Task RefreshAsync() => HistoryList.ItemsSource = await Task.Run(() => service.Repository.Search());
    internal void Toggle()
    {
        if (AppWindow.IsVisible) AppWindow.Hide();
        else { host.RememberTarget(); Activate(); }
    }
    internal async void Settings_Click(object sender, RoutedEventArgs e)
    {
        var pause = new ToggleSwitch { Header = "暂停捕获", IsOn = service.Paused };
        pause.Toggled += (_, _) => service.Paused = pause.IsOn;
        var dialog = new ContentDialog { XamlRoot = Root.XamlRoot, Title = "设置", Content = pause, CloseButtonText = "完成" };
        await dialog.ShowAsync();
    }
    internal void Quit() { host.Dispose(); Application.Current.Exit(); }
}
