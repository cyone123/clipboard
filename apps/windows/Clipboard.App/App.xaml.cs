using Microsoft.UI.Xaml;

namespace Clip;

public partial class App : Application
{
    private Mutex? instance;
    private MainWindow? window;
    public App() => InitializeComponent();
    protected override void OnLaunched(LaunchActivatedEventArgs args)
    {
        instance = new Mutex(true, "Local\\Clip.Desktop.P1", out var created);
        if (!created) { Native.SignalExisting(); Exit(); return; }
        window = new MainWindow();
        window.Activate();
    }
}
