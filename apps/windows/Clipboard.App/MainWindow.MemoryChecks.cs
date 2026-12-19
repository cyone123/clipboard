using System.Diagnostics;
using System.Text.Json;

namespace Clip;

public sealed partial class MainWindow
{
    internal async Task WaitForPanelReadyAsync()
    {
        await panelRefresh;
        var complete = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, () =>
        {
            Root.UpdateLayout();
            UiStartupTrace.Mark("history-layout-ready");
            complete.SetResult();
        });
        await complete.Task;
    }

    internal async Task AcceptQueueConfirmationForCheckAsync()
    {
        using var timeout=new CancellationTokenSource(TimeSpan.FromSeconds(5));
        while(true)
        {
            if(FindButton(Root,"新建队列",false) is {} inlineButton) {Invoke(inlineButton);return;}
            foreach(var popup in Microsoft.UI.Xaml.Media.VisualTreeHelper.GetOpenPopupsForXamlRoot(Root.XamlRoot))
                if(popup.Child is {} child && FindButton(child,"新建队列",false) is {} button) {Invoke(button);return;}
            await Task.Delay(25,timeout.Token);
        }
    }

    internal async Task<WeakReference[]> ExerciseLifecycleUiAsync()
    {
        OpenSettings();
        await settingsPage!.UsageRefresh;
        var references = new List<WeakReference> { new(settingsPage) };
        if (settingsPage.LanControlReference is { } control) references.Add(control);
        CloseSettings(restoreFocus: false);
        return references.ToArray();
    }

    internal async Task CheckDeferredDialogReleaseAsync()
    {
        var dialog = new Microsoft.UI.Xaml.Controls.ContentDialog
        {
            XamlRoot = Root.XamlRoot, Title = "Lifecycle operation", CloseButtonText = "关闭"
        };
        dialogOpen = true;
        var operation = ShowDialogAsync(dialog);
        try
        {
            await Task.Delay(100);
            HidePanel();
            await Task.Delay(runtime.HiddenLifetime + TimeSpan.FromMilliseconds(500));
            if (!ReferenceEquals(runtime.Window, this)) throw new InvalidOperationException("Pending dialog lost its window");
        }
        finally { dialog.Hide(); await operation; dialogOpen = false; }
    }

    internal async Task CheckDeferredSaveReleaseAsync()
    {
        using var gate = new ManualResetEventSlim();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var command = service.ChangeQueueAsync(_ => { entered.SetResult(); gate.Wait(); });
        await entered.Task;
        Task? save = null;
        try
        {
            OpenSettings();
            save = settingsPage!.SaveAppearanceForCheckAsync("Dark", effects: false);
            HidePanel();
            await Task.Delay(runtime.HiddenLifetime + TimeSpan.FromMilliseconds(500));
            if (!ReferenceEquals(runtime.Window, this)) throw new InvalidOperationException("Pending save lost its window");
        }
        finally
        {
            gate.Set();
            await command;
            if (save is not null) await save;
        }
    }

    // Opt-in isolated diagnostic: --smoke-test --settings-memory-test. Never run
    // collections in the normal application; here they distinguish retained pages
    // from garbage that simply has not been collected yet.
    internal async Task SettingsMemoryCheckAsync()
    {
        if (!App.IsSettingsMemoryTest || lan is null) throw new InvalidOperationException("Isolated LAN settings test unavailable");
        await service.SaveSettingsAsync(service.Settings with { Paused = true, VisualEffects = false });
        Activate();
        await Task.Delay(300);
        var pages = new List<WeakReference>();
        var controls = new List<WeakReference>();
        var samples = new List<object>();
        var collectBetweenCycles = !Environment.GetCommandLineArgs().Contains("--settings-memory-natural");
        await Sample(0);
        for (var cycle = 1; cycle <= 100; cycle++)
        {
            OpenSettings();
            if (pages.Count == 0)
            {
                pages.Add(new(settingsPage!));
                controls.Add(settingsPage!.LanControlReference ?? throw new InvalidOperationException("LAN settings missing"));
            }
            else if (!ReferenceEquals(pages[0].Target, settingsPage)
                || !ReferenceEquals(controls[0].Target, settingsPage!.LanControlReference?.Target))
                throw new InvalidOperationException("Settings or LAN controls were recreated during navigation");
            await Task.Delay(100); // Exercise Loaded, templates and queued usage updates.
            await settingsPage!.UsageRefresh;
            CloseSettings(restoreFocus: false);
            CheckInactiveSettings();
            await Task.Delay(100); // Allow Unloaded and dispatcher callbacks to complete.
            if (cycle % 5 == 0) await Sample(cycle);
        }
        if (!collectBetweenCycles) await Sample(100, collect: true);
        DisposeSettingsCache();
        await Sample(100, collect: true);
        await File.WriteAllTextAsync(Path.Combine(AppContext.BaseDirectory, "settings-memory-result.json"),
            JsonSerializer.Serialize(samples, new JsonSerializerOptions { WriteIndented = true }));
        if (pages.Any(r => r.IsAlive) || controls.Any(r => r.IsAlive))
            throw new InvalidOperationException("Disposed settings cache survived diagnostic collections");

        async Task Sample(int cycle, bool? collect = null)
        {
            var collected = collect ?? collectBetweenCycles;
            if (collected)
            {
                GC.Collect(); GC.WaitForPendingFinalizers(); GC.Collect();
                await Task.Delay(150);
                GC.Collect(); GC.WaitForPendingFinalizers(); GC.Collect();
            }
            using var process = Process.GetCurrentProcess();
            samples.Add(new
            {
                Cycle = cycle, Collected = collected, CacheReleased = cachedSettingsPage is null,
                PagesAlive = pages.Count(r => r.IsAlive), LanControlsAlive = controls.Count(r => r.IsAlive),
                ManagedBytes = GC.GetTotalMemory(false), process.PrivateMemorySize64, process.WorkingSet64, process.HandleCount
            });
        }
    }
    private void CheckInactiveSettings()
    {
        if (settingsPage is not null || cachedSettingsPage?.IsActive != false
            || cachedSettingsPage.LanControlReference?.Target is not LanSettingsControl control
            || control.IsActive || control.RefreshTimerRunning)
            throw new InvalidOperationException("Hidden settings retained an active visit or refresh timer");
    }
}
