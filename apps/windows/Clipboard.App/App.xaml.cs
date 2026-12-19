using Microsoft.UI.Xaml;

namespace Clip;

public partial class App : Application
{
    internal static bool IsUiProcess => Environment.GetCommandLineArgs().Contains("--ui");
    internal static bool IsProcessTest => Environment.GetCommandLineArgs().Contains("--process-lifecycle-test") || Environment.GetCommandLineArgs().Contains("--process-parent-probe");
    internal static bool IsSmokeTest => Environment.GetCommandLineArgs().Contains("--smoke-test");
    internal static bool IsSettingsMemoryTest => IsSmokeTest && Environment.GetCommandLineArgs().Contains("--settings-memory-test");
    internal static bool IsFileTransferTest => IsSmokeTest && Environment.GetCommandLineArgs().Contains("--file-transfer-test");
    private Mutex? instance;
    private DesktopRuntime? runtime;
    internal static bool IsLifecycleTest => IsSmokeTest && Environment.GetCommandLineArgs().Contains("--lifecycle-test");
    private bool uiResourcesLoaded;
    internal bool UiResourcesLoaded => uiResourcesLoaded;
    internal void EnsureUiResources()
    {
        if (uiResourcesLoaded) return;
        UiStartupTrace.Mark("controls-start");
        Resources.MergedDictionaries.Add(new Microsoft.UI.Xaml.Controls.XamlControlsResources());
        UiStartupTrace.Mark("controls-ready");
        uiResourcesLoaded = true;
    }
    public App()
    {
        UiStartupTrace.Mark("app-constructor");
        InitializeComponent();
        UiStartupTrace.Mark("app-initialized");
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
            UiStartupTrace.Mark("launched");
            DispatcherShutdownMode = DispatcherShutdownMode.OnExplicitShutdown;
            if (IsUiProcess)
            {
                var name=Environment.GetEnvironmentVariable("CLIP_UI_PIPE") ?? throw new InvalidOperationException("界面必须由后台启动。");
                var parent=int.Parse(Environment.GetEnvironmentVariable("CLIP_UI_PARENT")!);
                var client=new DesktopPipeClient(name,parent,null!);
                var state=await client.CallAsync<DesktopState>("state");
                UiStartupTrace.Mark("initial-state");
                if(state.Protocol!=1 || state.ParentId!=parent) throw new InvalidOperationException("后台协议版本不匹配。");
                client.State=state;
                runtime=new DesktopRuntime(client);
                UiStartupTrace.Mark("ui-runtime");
                await runtime.StartUiAsync();
                return;
            }
            instance = new Mutex(true, IsSmokeTest ? $"Local\\Clip.Smoke.{Environment.ProcessId}" : "Local\\Clip.Desktop.P1", out var created);
            if (!created) { Native.SignalExisting(); Exit(); return; }
            DispatcherShutdownMode = DispatcherShutdownMode.OnExplicitShutdown;
            var diagnosticClipboard = IsLifecycleTest || IsProcessTest ? new DesktopRuntime.DiagnosticClipboard() : null;
            runtime = IsLifecycleTest || IsProcessTest
                ? new DesktopRuntime(diagnosticClipboard, diagnosticClipboard, () => true, _ => Task.FromResult(diagnosticClipboard!.PasteSucceeds))
                : new DesktopRuntime();
            if(IsProcessTest)
            {
                if(Environment.GetCommandLineArgs().Contains("--process-parent-probe")) { await runtime.ParentLifetimeProbeAsync(); return; }
                await runtime.ProcessLifecycleCheckAsync();
                await File.WriteAllTextAsync(Path.Combine(AppContext.BaseDirectory,"smoke-result.json"),"{\"passed\":true}");
                await runtime.QuitAsync(); return;
            }
            if (IsSmokeTest && Environment.GetCommandLineArgs().Contains("--lifecycle-memory-test"))
            {
                await UiLifetimeMemoryCheck.RunAsync(runtime.Service, () => { runtime.ShowPanel(); return runtime.Window!; },
                    runtime.HidePanel, () => runtime.HiddenLifetime = TimeSpan.FromMilliseconds(300));
                await runtime.QuitAsync();
                return;
            }
            if (IsLifecycleTest)
            {
                await runtime.LifecycleCheckAsync(diagnosticClipboard!);
                await File.WriteAllTextAsync(Path.Combine(AppContext.BaseDirectory, "smoke-result.json"), "{\"passed\":true,\"checks\":[\"background and panel lifecycle\"]}");
                await runtime.QuitAsync();
                return;
            }
            if (IsSmokeTest)
            {
                var window = runtime.CreatePanel();
                if (IsFileTransferTest)
                {
                    await window.FileTransferCheckAsync();
                    await File.WriteAllTextAsync(Path.Combine(AppContext.BaseDirectory, "smoke-result.json"),
                        "{\"passed\":true,\"checks\":[\"transfer and settings buttons have equal size\",\"unread dot follows pending invitations\",\"incoming invitation opens in transfer dialog\",\"back returns to transfer list\",\"accept authorizes upload\",\"batch refresh preserves list and row identities\",\"batch progress preserves containers, scroll offset and layout\",\"batch row labels update in place\"]}");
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

        }
        catch (Exception ex)
        {
            Diagnostics.Log("startup", ex);
            if (IsSmokeTest) await File.WriteAllTextAsync(Path.Combine(AppContext.BaseDirectory, IsUiProcess ? $"ui-error-{Environment.ProcessId}.json" : "smoke-result.json"), System.Text.Json.JsonSerializer.Serialize(new { passed = false, error = ex.ToString() }));
            else Native.ShowStartupError();
            Exit();
        }
    }
}
