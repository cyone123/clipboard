using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;

namespace Clip;

// The UI thread and its native message window outlive every XAML panel.
internal sealed partial class DesktopRuntime
{
    internal readonly DispatcherQueue Dispatcher = DispatcherQueue.GetForCurrentThread();
    internal readonly Native Host;
    internal readonly IClipboardWriter Clipboard;
    internal readonly HistoryService Service;
    internal readonly LanManager? Lan;
    internal readonly WebDavManager? WebDav;
    internal MainWindow? Window { get; private set; }
    internal bool CapturePaused => Service?.Paused ?? false;
    internal bool QueueCollecting => Service?.QueueCollecting ?? false;
    private bool queueOperation;
    internal bool QueueOperation { get => peer?.State.QueueOperation ?? queueOperation; private set => queueOperation=value; }
    private bool pasting;
    internal bool Pasting { get => peer?.State.Pasting ?? pasting; private set => pasting=value; }
    internal bool Quitting { get; private set; }
    private string? trayInvite;
    internal string? TrayInvite { get => peer?.State.TrayInvite ?? trayInvite; private set => trayInvite=value; }
    internal string? Status { get; private set; }
    internal event Action? Changed;
    internal event Action? TransfersChanged;
    internal event Action<string>? StatusChanged;
    private readonly HashSet<string> notifiedFiles = [];
    private readonly DispatcherQueueTimer cleanupTimer;
    private readonly DispatcherQueueTimer releaseTimer;
    private long hiddenAt;
    private bool releasing;
    private Action? afterRelease;
    private Task? quitTask;
    private readonly Func<bool> restoreTarget;
    private readonly Func<nint, Task<bool>> requestPaste;
    internal TimeSpan HiddenLifetime { get; set; } = TimeSpan.FromSeconds(60);

    internal DesktopRuntime(IClipboardCapture? capture = null, IClipboardWriter? writer = null,
        Func<bool>? restoreTarget = null, Func<nint, Task<bool>>? requestPaste = null)
    {
        Host = new Native(this);
        var nativeClipboard = new ClipboardAccess(Host.MessageHwnd, Native.ClipboardSource);
        Clipboard = writer ?? nativeClipboard;
        Service = new HistoryService(capture ?? nativeClipboard, new HistoryRepository(), disableCapture: App.IsSmokeTest && !App.IsLifecycleTest && !App.IsProcessTest);
        this.restoreTarget = restoreTarget ?? Host.RestoreTarget;
        this.requestPaste = requestPaste ?? Native.RequestPasteAsync;
        if (!App.IsSmokeTest || App.IsSettingsMemoryTest || App.IsFileTransferTest || App.IsLifecycleTest || App.IsProcessTest)
        {
            try
            {
                Lan = new LanManager(Service, isolated: App.IsFileTransferTest || App.IsLifecycleTest || App.IsProcessTest);
                Lan.WriteRequested = WriteLanClipboardAsync;
                WebDav = new WebDavManager(Service, Lan);
                Service.LanDiagnostic = () => "LAN: " + Lan.DiagnosticsJson() + "\nWebDAV: " + WebDav.Diagnostics();
                Lan.Files.Changed += FilesChanged;
            }
            catch (Exception error)
            {
                Diagnostics.Log("sync-startup", error);
                Status = "LAN 身份初始化失败，本地功能可继续使用。";
            }
        }
        Host.ClipboardChanged += Capture;
        Service.Changed += ServiceChanged;
        Service.Status += ServiceStatus;
        if (!Host.ConfigureHotkeys(Service.Settings))
            Status = "部分快捷键冲突或重复，请在设置中更换。当前可用状态：" + Host.HotkeyStatus;
        Host.UpdateTray();
        cleanupTimer = Dispatcher.CreateTimer();
        cleanupTimer.Interval = TimeSpan.FromMinutes(15);
        cleanupTimer.Tick += Cleanup;
        cleanupTimer.Start();
        releaseTimer = Dispatcher.CreateTimer();
        releaseTimer.IsRepeating = false;
        releaseTimer.Tick += async (_, _) => await ReleasePanelIfDueAsync();
        if(!App.IsSmokeTest || App.IsProcessTest) uiProcess=new UiProcessSession(this);
    }

    private async void Capture() { if (!Quitting && !App.IsSmokeTest) await Service.CaptureAsync(); }
    private void ServiceChanged() => Dispatcher.TryEnqueue(() =>
    {
        if (Quitting) return;
        Host.UpdateTray();
        revision++;
        Changed?.Invoke();
    });
    private void ServiceStatus(string text) => Dispatcher.TryEnqueue(() => Report(text));
    private void Report(string text)
    {
        Status = text;
        StatusChanged?.Invoke(text);
    }
    private void Feedback(string text, bool queue = false)
    {
        if (Quitting) return;
        if(uiProcess is not null) { uiProcess.Open(queue ? "queue" : "history",text); return; }
        if (releasing) { afterRelease = () => Feedback(text, queue); return; }
        ShowPanel();
        if (queue) Window?.ShowQueue();
        Report(text);
    }
    private async void Cleanup(DispatcherQueueTimer sender, object args)
    {
        if (Quitting || Service.Settings.HistoryRetentionDays == 0) return;
        try { await Service.CleanExpiredHistoryAsync(); }
        catch (Exception error) { Diagnostics.Log("history-retention", error); }
    }
    private void FilesChanged() => Dispatcher.TryEnqueue(() =>
    {
        if (Quitting || Lan is null) return;
        var ids = Lan.Files.Rows.Where(x => x.Recipient == Lan.Files.LocalId && x.State == "pending")
            .Select(x => x.File.Id).Concat(Lan.Files.Batch.Rows.Where(x => x.Recipient == Lan.Files.LocalId && x.State == "pending")
                .Select(x => x.Task.Id)).ToArray();
        foreach (var id in ids)
        {
            if (!notifiedFiles.Add(id)) continue;
            TrayInvite = id;
            if (!App.IsSmokeTest) Host.NotifyFileInvite();
        }
        notifiedFiles.IntersectWith(ids);
        TransfersChanged?.Invoke();
    });

    internal MainWindow CreatePanel()
    {
        if(uiProcess is not null) throw new InvalidOperationException("后台进程不能创建界面窗口。");
        if (Window is not null) return Window;
        ((App)Application.Current).EnsureUiResources();
        Window = new MainWindow(this);
        return Window;
    }
    internal void ShowPanel()
    {
        if (Quitting) return;
        if(uiProcess is not null) { uiProcess.Open(); return; }
        if (releasing) { afterRelease = ShowPanel; return; }
        Host.RememberTarget();
        releaseTimer.Stop();
        hiddenAt = 0;
        CreatePanel().ShowPanel();
    }
    internal void Toggle()
    {
        if(uiProcess is not null) { uiProcess.Open("toggle"); return; }
        if (Window?.AppWindow.IsVisible == true && Host.IsPanelForeground) HidePanel();
        else ShowPanel();
    }
    internal void OpenSettings()
    {
        if (Quitting) return;
        if(uiProcess is not null) { uiProcess.Open("settings"); return; }
        if (releasing) { afterRelease = OpenSettings; return; }
        ShowPanel(); Window?.Settings_Click(this, new RoutedEventArgs());
    }
    internal void OpenTransferPanel(bool fromNotice = false)
    {
        if (Quitting) return;
        if(uiProcess is not null) { uiProcess.Open("transfers",notice:fromNotice); return; }
        if (releasing) { afterRelease = () => OpenTransferPanel(fromNotice); return; }
        ShowPanel(); Window?.OpenTransferPanel(fromNotice);
    }
    internal void HidePanel() { if(uiProcess is not null) { if(uiProcess.ProcessId!=0) uiProcess.Open("hide"); } else Window?.HidePanel(); }
    internal void PanelShown() { hiddenAt = 0; releaseTimer.Stop(); }
    internal void PanelHidden()
    {
        hiddenAt = Environment.TickCount64;
        releaseTimer.Stop();
        releaseTimer.Interval = HiddenLifetime;
        releaseTimer.Start();
    }
    internal async Task ReleasePanelIfDueAsync()
    {
        var panel = Window;
        if (Quitting || releasing || panel is null || panel.AppWindow.IsVisible || hiddenAt == 0) return;
        var remaining = HiddenLifetime.TotalMilliseconds - (Environment.TickCount64 - hiddenAt);
        if (remaining > 0)
        {
            releaseTimer.Interval = TimeSpan.FromMilliseconds(Math.Max(1, remaining));
            releaseTimer.Start();
            return;
        }
        if (panel.HasPendingOperation)
        {
            releaseTimer.Interval = TimeSpan.FromMilliseconds(250);
            releaseTimer.Start();
            return;
        }
        releasing = true;
        try
        {
            await panel.DestroyAsync();
            Window = null;
            hiddenAt = 0;
            if(peer is not null)
            {
                await peer.CallAsync<bool>("ui.retire",navigationSequence);
                Quitting=true; peerTimer?.Stop(); Application.Current.Exit();
            }
        }
        finally
        {
            releasing = false;
            var reopen = afterRelease; afterRelease = null;
            if (!Quitting) reopen?.Invoke();
        }
    }

    internal async Task WriteItemAsync(HistoryItem item, Func<bool>? allowed = null)
    {
        if(peer is not null) { await peer.CallAsync<bool>("clipboard.item",item.Id); return; }
        if (item.Kind == "image")
        {
            var data = await Task.Run(() => Service.PrepareClipboardImageAsync(item));
            if (!Quitting && allowed?.Invoke() != false) Clipboard.WriteImage(data.Png, data.Dib, data.FilePath);
        }
        else if (!Quitting && allowed?.Invoke() != false)
        {
            if (item.Kind == "files") Clipboard.WriteFiles(item.Text!.Split('\n'));
            else Clipboard.WriteText(item.Text ?? "");
        }
    }
    internal Task WriteLanClipboardAsync(Clip.Lan.Change asset, Func<bool> allowed)
    {
        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        if (!Dispatcher.TryEnqueue(async () =>
        {
            try
            {
                if (!Quitting && allowed())
                {
                    var item = await Task.Run(() => Service.Repository.ActiveLanItem(asset.ContentId));
                    if (item is null) throw new InvalidOperationException("Realtime content unavailable");
                    await WriteItemAsync(item, allowed);
                }
                done.SetResult();
            }
            catch (Exception error) { done.SetException(error); }
        })) done.SetException(new InvalidOperationException("Background dispatcher unavailable"));
        return done.Task;
    }

    internal async void ToggleCapture()
    {
        if (Quitting) return;
        if(peer is not null) { await peer.CallAsync<bool>("capture.toggle"); return; }
        try { await Service.SaveSettingsAsync(Service.Settings with { Paused = !Service.Paused }); }
        catch (Exception error) { Diagnostics.Log("pause", error); Feedback("暂停状态保存失败，请重试。"); }
    }
    internal bool CommandsBlocked => CommandBlocked(fromUi:false);
    private bool CommandBlocked(bool fromUi) => Quitting || QueueOperation || Pasting ||
        Window?.CommandsBlocked == true || !fromUi && uiProcess?.Busy == true;
    internal async Task<bool> ChangeQueueAsync(Action<HistoryRepository> action, bool fromUi=false)
    {
        if (CommandBlocked(fromUi)) return false;
        QueueOperation = true;
        try { await Service.ChangeQueueAsync(action); Host.UpdateTray(); return true; }
        catch (Exception error)
        {
            Diagnostics.Log("queue-edit", error);
            Feedback(error is InvalidOperationException ? error.Message : "队列更新失败，请重试。");
            return false;
        }
        finally { QueueOperation = false; }
    }
    internal async void BackQueue() => await ChangeQueueAsync(r => r.BackQueue());
    internal async void ToggleQueueCollection() => await ToggleQueueCollectionAsync();
    internal async Task ToggleQueueCollectionAsync(bool fromUi=false)
    {
        if(peer is not null) { await peer.CallAsync<bool>("queue.collect"); return; }
        if (CommandBlocked(fromUi)) return;
        QueueOperation = true;
        try
        {
            var state = await Task.Run(Service.Repository.GetQueueState);
            if (state.Collecting) await Service.SetQueueCollectingAsync(false);
            else
            {
                var reset = state.Count > 0 && Service.Settings.QueueStartBehavior == "Replace";
                if (state.Count > 0 && Service.Settings.QueueStartBehavior == "Ask")
                {
                    if(uiProcess is null) ShowPanel();
                    var choice = uiProcess is not null ? await uiProcess.ConfirmCollectionAsync() : await Window!.ConfirmQueueCollectionAsync();
                    if (choice is null) return;
                    reset = choice.Value;
                }
                if (Quitting) return;
                await Service.SetQueueCollectingAsync(true, reset);
                if (Service.Paused) Feedback("队列收集已开启，但捕获处于暂停状态。请在设置中恢复捕获。");
            }
            Host.UpdateTray();
        }
        catch (Exception error) { Diagnostics.Log("queue-collection", error); Feedback("无法切换队列收集状态，请重试。"); }
        finally { QueueOperation = false; }
    }
    internal async void PasteQueueNext() => await PasteQueueNextAsync();
    internal async Task PasteQueueNextAsync(bool fromUi=false)
    {
        if(peer is not null)
        {
            Native.AllowSetForegroundWindow((uint)peer.ParentId);
            await peer.CallAsync<bool>("queue.paste"); return;
        }
        if (CommandBlocked(fromUi) || Window?.SettingsOpen == true || !fromUi && uiProcess?.SettingsOpen == true) return;
        Pasting = true;
        QueuePasteLease? lease = null;
        var triggered = false;
        try
        {
            lease = await Service.BeginQueuePasteAsync();
            Host.UpdateTray();
            if (lease is null)
            {
                var state = await Task.Run(Service.Repository.GetQueueState);
                Feedback(state.Count == 0 ? "队列为空，请复制内容或从历史记录添加。" : "队列已完成，可回退后重新粘贴。", queue: true);
                return;
            }
            var target = Host.Target;
            await WriteItemAsync(lease.Item);
            HidePanel();
            if (!restoreTarget())
            { Feedback("内容已复制；无法恢复目标窗口。游标未推进，请手动粘贴或重试。"); return; }
            await Task.Delay(80);
            triggered = !Quitting && await requestPaste(target);
            if (!triggered) Feedback("内容已复制；未能请求粘贴。游标未推进，请手动粘贴或重试。");
        }
        catch (Exception error) { Diagnostics.Log("queue-paste", error); Feedback("队列粘贴失败，游标未推进。请检查内容后重试。"); }
        finally
        {
            try { if (lease is not null) await Service.FinishQueuePasteAsync(lease, triggered); }
            catch (Exception error) { Diagnostics.Log("queue-cursor", error); Feedback("队列进度保存失败。请重新启动应用并确认游标后重试。"); }
            Pasting = false;
        }
    }

    internal async void Quit() => await QuitAsync();
    internal Task QuitAsync() => peer is not null ? QuitUiAsync() : quitTask ??= StopAsync();
    private async Task StopAsync()
    {
        Quitting = true;
        cleanupTimer.Stop(); releaseTimer.Stop();
        Host.ClipboardChanged -= Capture;
        if(uiProcess is not null) await uiProcess.StopAsync();
        CancelOutgoingPair();
        // Let in-flight leases and UI operations finish before stopping the capture queue.
        Window?.PrepareForExit();
        while (QueueOperation || Pasting || Window?.HasPendingOperation == true || releasing) await Task.Delay(25);
        if (Window is { } panel) { await panel.DestroyAsync(); Window = null; }
        if (WebDav is not null) await WebDav.DisposeAsync();
        if (Lan is not null) { Lan.Files.Changed -= FilesChanged; await Lan.DisposeAsync(); }
        await Service.DrainAsync();
        Service.Changed -= ServiceChanged;
        Service.Status -= ServiceStatus;
        if(uiProcess is not null) await uiProcess.DisposeAsync();
        Host.Dispose();
        Application.Current.Exit();
    }
}
