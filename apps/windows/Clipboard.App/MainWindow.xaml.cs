using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Windows.Graphics;

namespace Clip;

public sealed partial class MainWindow : Window
{
    private readonly Native host;
    public MainWindow()
    {
        InitializeComponent();
        Title = "Clip";
        SystemBackdrop = new DesktopAcrylicBackdrop();
        AppWindow.Resize(new SizeInt32(480, 640));
        host = new Native(this);
        AppWindow.Closing += (_, e) => { e.Cancel = true; AppWindow.Hide(); };
    }
    internal void Toggle()
    {
        if (AppWindow.IsVisible) AppWindow.Hide();
        else { host.RememberTarget(); Activate(); }
    }
    internal async void Settings_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new ContentDialog { XamlRoot = Root.XamlRoot, Title = "设置", Content = "Clip · Windows 本地优先剪贴板", CloseButtonText = "完成" };
        await dialog.ShowAsync();
    }
    internal void Quit() { host.Dispose(); Application.Current.Exit(); }
}
