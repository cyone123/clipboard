using Microsoft.UI.Xaml;

namespace Clip;

public partial class App : Application
{
    internal static bool IsSmokeTest => Environment.GetCommandLineArgs().Contains("--smoke-test");
    internal static bool IsSettingsMemoryTest => IsSmokeTest && Environment.GetCommandLineArgs().Contains("--settings-memory-test");
    internal static bool IsFileTransferTest => IsSmokeTest && Environment.GetCommandLineArgs().Contains("--file-transfer-test");
    private Mutex? instance;
    private MainWindow? window;
    public App()
    {
        InitializeComponent();
        if (IsSmokeTest)
        {
            UnhandledException += (_, e) => File.WriteAllText(Path.Combine(AppContext.BaseDirectory, "smoke-result.json"),
                System.Text.Json.JsonSerializer.Serialize(new { passed = false, error = e.Exception.ToString() }));
            DebugSettings.IsXamlResourceReferenceTracingEnabled = true;
            DebugSettings.XamlResourceReferenceFailed += (_, e) => File.AppendAllText(Path.Combine(AppContext.BaseDirectory, "smoke-resource-errors.txt"), e.Message + Environment.NewLine);
        }
    }
    protected override async void OnLaunched(LaunchActivatedEventArgs args)
    {
        try
        {
            instance = new Mutex(true, IsSmokeTest ? $"Local\\Clip.Smoke.{Environment.ProcessId}" : "Local\\Clip.Desktop.P1", out var created);
            if (!created) { Native.SignalExisting(); Exit(); return; }
            window = new MainWindow();
            if (IsSmokeTest)
            {
                if (IsFileTransferTest)
                {
                    await window.FileTransferCheckAsync();
                    await File.WriteAllTextAsync(Path.Combine(AppContext.BaseDirectory, "smoke-result.json"),
                        "{\"passed\":true,\"checks\":[\"transfer and settings buttons have equal size\",\"unread dot follows pending invitations\",\"incoming invitation opens in transfer dialog\",\"back returns to transfer list\",\"accept authorizes upload\"]}");
                    window.Quit();
                    return;
                }
                if (IsSettingsMemoryTest)
                {
                    await window.SettingsMemoryCheckAsync();
                    await File.WriteAllTextAsync(Path.Combine(AppContext.BaseDirectory, "smoke-result.json"),
                        "{\"passed\":true,\"checks\":[\"100 settings cycles reuse one page and LAN control\",\"hidden settings stop refresh timer\",\"disposed settings cache is collectable\"]}");
                    window.Quit();
                    return;
                }
                await window.SmokeCheckAsync();
                await File.WriteAllTextAsync(Path.Combine(AppContext.BaseDirectory, "smoke-result.json"), "{\"passed\":true,\"checks\":[\"WinUI shell\",\"settings XAML\",\"settings lazy creation, reuse and stale-save isolation\",\"queue navigation and bindings\",\"queue collection controls\",\"automatic collection stop before paste\",\"queue collection preference binding and behavior\",\"automatic queue settings and recovery UI\",\"queue cursor and empty state\",\"history scroll after queue add\",\"queue image preview\",\"confirmation button layout\",\"theme resources\",\"native listener\",\"SQLite\"]}");
                window.Quit();
            }
            else window.ShowPanel();
        }
        catch (Exception ex)
        {
            Diagnostics.Log("startup", ex);
            if (IsSmokeTest) await File.WriteAllTextAsync(Path.Combine(AppContext.BaseDirectory, "smoke-result.json"), System.Text.Json.JsonSerializer.Serialize(new { passed = false, error = ex.ToString() }));
            else Native.ShowStartupError();
            Exit();
        }
    }
}
