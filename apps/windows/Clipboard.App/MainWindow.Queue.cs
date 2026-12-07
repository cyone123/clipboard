using System.Collections.ObjectModel;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace Clip;

public sealed partial class MainWindow
{
    private readonly ObservableCollection<PasteQueueRow> queueRows = new();
    private bool queueVisible;
    private bool queueOperation;
    private bool queueDragging;
    private long queueRevision;
    private long dragRevision;
    private int queueRefreshVersion;
    internal bool QueueCollecting => service?.QueueCollecting ?? false;

    private void FocusCurrentList()
    {
        if (queueVisible) QueueList.Focus(FocusState.Programmatic);
        else SearchBox.Focus(FocusState.Programmatic);
    }
    private void SetQueueVisible(bool visible)
    {
        SetMultiSelecting(false);
        ++searchVersion; ++queueRefreshVersion;
        var enteringQueue = visible && !queueVisible;
        if (queueVisible != visible) thumbnails.Reset(clearCache: false);
        queueVisible = visible;
        HistoryTab.IsChecked = !visible && !favorites;
        FavoritesTab.IsChecked = !visible && favorites;
        QueueTab.IsChecked = visible;
        HistoryContent.Visibility = visible ? Visibility.Collapsed : Visibility.Visible;
        QueueContent.Visibility = visible ? Visibility.Visible : Visibility.Collapsed;
        SearchBox.Visibility = FilterButton.Visibility = visible ? Visibility.Collapsed : Visibility.Visible;
        HideFavoritesFilter.Visibility = favorites ? Visibility.Collapsed : Visibility.Visible;
        UpdateFilterIndicator();
        MultiSelectButton.Visibility = visible ? Visibility.Collapsed : Visibility.Visible;
        if (visible) rows.Clear();
        // The queue retains its containers while collapsed, so Loaded and
        // EffectiveViewportChanged need not fire again for the same visible rows.
        if (enteringQueue)
            DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, () =>
            {
                if (!queueVisible || panelHidden || quitting || settingsPage is not null) return;
                QueueList.UpdateLayout();
                RefreshRealizedThumbnails();
            });
    }
    private async void QueueTab_Click(object sender, RoutedEventArgs e)
    { SetQueueVisible(true); await RefreshQueueAsync(); FocusCurrentList(); }

    private async Task RefreshQueueAsync()
    {
        if (!ready || !queueVisible || panelHidden || quitting || settingsPage is not null || queueDragging) return;
        var version = ++queueRefreshVersion;
        (PasteQueueState State, IReadOnlyList<PasteQueueRow> Items) result;
        try { result = await Task.Run(service.Repository.GetQueueView); }
        catch (Exception ex) { Diagnostics.Log("queue-load", ex); ShowStatus("读取队列失败，请重试。"); return; }
        if (version != queueRefreshVersion || !queueVisible || panelHidden || quitting || settingsPage is not null || queueDragging) return;
        var selectedId = (QueueList.SelectedItem as PasteQueueRow)?.Id;
        queueRevision = result.State.Revision;
        if (!queueRows.SequenceEqual(result.Items))
        {
            queueRows.Clear();
            foreach (var row in result.Items) queueRows.Add(row);
        }
        QueueList.SelectedItem = queueRows.FirstOrDefault(r => r.Id == selectedId)
            ?? queueRows.FirstOrDefault(r => r.Position == result.State.Cursor);
        var state = result.State;
        QueueStatus.Text = state.Collecting ? "正在收集" : state.Busy ? "正在请求粘贴" : state.State == "Completed" ? "队列已完成" : state.Count == 0 ? "队列为空" : "待粘贴";
        CollectButton.Content = state.Collecting ? "结束收集" : "开始收集";
        CollectButton.Visibility = service.Settings.QueueCollectionMode == "Automatic" ? Visibility.Collapsed : Visibility.Visible;
        QueueProgress.Text = $"已触发 {state.Cursor} / {state.Count} 项。" + (state.Collecting ? "粘贴下一项时将自动结束收集。" : "");
        QueueEmpty.Visibility = state.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        RestoreQueueButton.Visibility = state.HasPrevious ? Visibility.Visible : Visibility.Collapsed;
        QueueList.CanDragItems = QueueList.CanReorderItems = !state.Busy && !queueOperation;
    }
    private async Task<bool> QueueActionAsync(Action<HistoryRepository> action)
    {
        if (queueOperation || queueDragging || pasting || dialogOpen || quitting) return false;
        queueOperation = true;
        try { await service.ChangeQueueAsync(action); host.UpdateTray(); return true; }
        catch (Exception ex) { Diagnostics.Log("queue-edit", ex); ShowPanel(); ShowStatus(ex is InvalidOperationException ? ex.Message : "队列更新失败，请重试。"); return false; }
        finally { queueOperation = false; await RefreshAsync(preserveRows: true); }
    }
    private async void RowQueue_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.Tag is HistorySummary item) await AddQueueAsync(new[] { item.Id });
    }
    private async Task AddQueueAsync(string[] ids)
    {
        if (ids.Length == 0) return;
        var added = await QueueActionAsync(r => r.AddToQueue(ids));
        // Explicit feedback because the user remains in the history tab.
        if (added && !queueVisible) ShowStatus("已将所选内容加入队列。");
    }

    private async void Collect_Click(object sender, RoutedEventArgs e) => await ToggleQueueCollectionAsync();
    internal async void ToggleQueueCollection() => await ToggleQueueCollectionAsync();
    private async Task ToggleQueueCollectionAsync()
    {
        if (queueOperation || pasting || queueDragging || dialogOpen || quitting) return;
        queueOperation = true;
        try
        {
            var state = await Task.Run(service.Repository.GetQueueState);
            if (state.Collecting) await service.SetQueueCollectingAsync(false);
            else
            {
                var reset = state.Count > 0 && service.Settings.QueueStartBehavior == "Replace";
                if (state.Count > 0 && service.Settings.QueueStartBehavior == "Ask")
                {
                    ShowPanel(); dialogOpen = true;
                    try
                    {
                        var dialog = new ConfirmationDialog
                        {
                            XamlRoot = Root.XamlRoot, Title = "开始队列收集",
                            Content = "继续向当前队列添加内容，或清空当前队列后重新收集。",
                            PrimaryButtonText = "继续收集", SecondaryButtonText = "新建队列", CloseButtonText = "取消",
                            DefaultButton = ContentDialogButton.Primary, DestructiveButton = ContentDialogButton.Secondary
                        };
                        var choice = await dialog.ShowConfirmationAsync();
                        if (choice == ContentDialogResult.None) return;
                        reset = choice == ContentDialogResult.Secondary;
                    }
                    finally { dialogOpen = false; }
                }
                await service.SetQueueCollectingAsync(true, reset);
                if (service.Paused) { ShowPanel(); ShowStatus("队列收集已开启，但捕获处于暂停状态。请在设置中恢复捕获。"); }
            }
            host.UpdateTray();
        }
        catch (Exception ex) { Diagnostics.Log("queue-collection", ex); ShowPanel(); ShowStatus("无法切换队列收集状态，请重试。"); }
        finally { queueOperation = false; await RefreshAsync(); }
    }
    private async void ClearQueue_Click(object sender, RoutedEventArgs e)
    {
        if (queueOperation || pasting || queueDragging || dialogOpen) return;
        dialogOpen = true;
        try
        {
            var dialog = new ConfirmationDialog
            {
                XamlRoot = Root.XamlRoot, Title = "清空队列？", Content = "将清空当前队列和上一队列恢复记录，并结束收集。清空后无法恢复队列，历史记录不受影响。",
                PrimaryButtonText = "清空", CloseButtonText = "取消", DefaultButton = ContentDialogButton.Close,
                DestructiveButton = ContentDialogButton.Primary
            };
            if (await dialog.ShowConfirmationAsync() != ContentDialogResult.Primary) return;
        }
        finally { dialogOpen = false; }
        await QueueActionAsync(r => r.ClearQueue());
        host.UpdateTray();
    }
    internal async void BackQueue() => await QueueActionAsync(r => r.BackQueue());
    private async void RestorePreviousQueue_Click(object sender, RoutedEventArgs e) =>
        await QueueActionAsync(r => r.RestorePreviousQueue());
    private async void QueueRemove_Click(object sender, RoutedEventArgs e)
    { if ((sender as FrameworkElement)?.Tag is string id) await QueueActionAsync(r => r.RemoveQueueEntry(id)); }
    private async void QueueUp_Click(object sender, RoutedEventArgs e) => await MoveQueueAsync(sender, -1);
    private async void QueueDown_Click(object sender, RoutedEventArgs e) => await MoveQueueAsync(sender, 1);
    private async Task MoveQueueAsync(object sender, int delta)
    {
        if ((sender as FrameworkElement)?.Tag is not string id) return;
        var ids = queueRows.Select(r => r.Id).ToList(); var index = ids.IndexOf(id); var target = index + delta;
        if (index < 0 || target < 0 || target >= ids.Count) return;
        (ids[index], ids[target]) = (ids[target], ids[index]);
        var revision = queueRevision;
        await QueueActionAsync(r => r.ReorderQueue(ids, revision));
    }
    private void Queue_DragItemsStarting(object sender, DragItemsStartingEventArgs e)
    {
        if (pasting || queueOperation || dialogOpen) { e.Cancel = true; return; }
        queueDragging = true; dragRevision = queueRevision; ++queueRefreshVersion;
    }
    private async void Queue_DragItemsCompleted(ListViewBase sender, DragItemsCompletedEventArgs args)
    {
        var ids = queueRows.Select(r => r.Id).ToArray(); var revision = dragRevision;
        queueDragging = false;
        await QueueActionAsync(r => r.ReorderQueue(ids, revision));
    }

    internal async void PasteQueueNext() => await PasteQueueNextAsync();
    private async Task PasteQueueNextAsync()
    {
        if (pasting || queueOperation || queueDragging || dialogOpen || quitting || settingsPage is not null) return;
        pasting = true;
        QueuePasteLease? lease = null;
        var triggered = false;
        try
        {
            lease = await service.BeginQueuePasteAsync();
            host.UpdateTray();
            if (lease is null)
            {
                ShowPanel(); SetQueueVisible(true);
                var state = await Task.Run(service.Repository.GetQueueState);
                ShowStatus(state.Count == 0 ? "队列为空，请复制内容或从历史记录添加。" : "队列已完成，可回退后重新粘贴。");
                return;
            }
            var target = host.Target;
            await WriteItemAsync(lease.Item);
            HidePanel();
            if (!host.RestoreTarget())
            { ShowPanel(); ShowStatus("内容已复制；无法恢复目标窗口。游标未推进，请手动粘贴或重试。"); return; }
            await Task.Delay(80);
            triggered = await Native.RequestPasteAsync(target);
            if (!triggered)
            { ShowPanel(); ShowStatus("内容已复制；未能请求粘贴。游标未推进，请手动粘贴或重试。"); }
            else Notice.IsOpen = false;
        }
        catch (Exception ex) { Diagnostics.Log("queue-paste", ex); ShowPanel(); ShowStatus("队列粘贴失败，游标未推进。请检查内容后重试。"); }
        finally
        {
            try { if (lease is not null) await service.FinishQueuePasteAsync(lease, triggered); }
            catch (Exception ex) { Diagnostics.Log("queue-cursor", ex); ShowPanel(); ShowStatus("队列进度保存失败。请重新启动应用并确认游标后重试。"); }
            pasting = false;
            await RefreshAsync();
        }
    }

    private async Task CheckQueueLifecycleAsync()
    {
        var item = service.Repository.UpsertText("Queue smoke test", null);
        await service.ChangeQueueAsync(r => r.AddToQueue(new[] { item.Id, item.Id }));
        SetQueueVisible(true);
        await RefreshQueueAsync();
        if (QueueList.Items.Count != 2 || HistoryContent.Visibility != Visibility.Collapsed)
            throw new InvalidOperationException("Queue navigation or manual duplicate binding failed");
        await service.SetQueueCollectingAsync(true);
        await RefreshQueueAsync();
        if (!QueueCollecting || CollectButton.Content?.ToString() != "结束收集")
            throw new InvalidOperationException("Queue collection controls failed");
        var lease = await service.BeginQueuePasteAsync();
        if (lease?.Item.Text != item.Text || QueueCollecting || service.Repository.GetQueueState().State != "Pasting")
            throw new InvalidOperationException("Automatic end of collection before paste failed");
        await service.FinishQueuePasteAsync(lease!, true);
        await RefreshQueueAsync();
        if (!QueueProgress.Text.Contains("1 / 2") || queueRows.First().Progress != "已触发")
            throw new InvalidOperationException("Queue cursor binding failed");
        await service.ChangeQueueAsync(r => { r.BackQueue(); r.ClearQueue(); });
        await RefreshQueueAsync();
        if (queueRows.Count != 0 || QueueEmpty.Visibility != Visibility.Visible)
            throw new InvalidOperationException("Queue empty state failed");
        var savedSettings = service.Settings;
        try
        {
            foreach (var behavior in new[] { "Auto", "Replace", "Append", "Ask" })
            {
                await service.SaveSettingsAsync(savedSettings with { QueueStartBehavior = behavior, Paused = false });
                OpenSettings();
                var box = settingsPage?.FindName("QueueStartBehaviorBox") as ComboBox;
                if (box?.Items.Count != 4 || (box.SelectedItem as ComboBoxItem)?.Tag?.ToString() != behavior)
                    throw new InvalidOperationException("Queue collection preference binding failed");
                CloseSettings(restoreFocus: false);
                if (behavior == "Ask") continue; // The interactive confirmation is not automated.
                await service.ChangeQueueAsync(r => r.AddToQueue(new[] { item.Id, item.Id }));
                await ToggleQueueCollectionAsync();
                var expectedCount = behavior == "Replace" ? 0 : 2;
                if (!QueueCollecting || service.Repository.GetQueueState().Count != expectedCount)
                    throw new InvalidOperationException("Queue collection preference was not applied");
                // Also exercise stopping an empty collecting queue without creating a paste lease.
                var next = await service.BeginQueuePasteAsync();
                if (QueueCollecting || (next is not null) != (expectedCount > 0))
                    throw new InvalidOperationException("Automatic collection stop with empty or appended queue failed");
                if (next is not null) await service.FinishQueuePasteAsync(next, false);
                await service.ChangeQueueAsync(r => r.ClearQueue());
            }
            await service.SaveSettingsAsync(savedSettings with { QueueCollectionMode = "Automatic", AutoQueueIntervalSeconds = 30 });
            OpenSettings();
            var modeBox = settingsPage?.FindName("QueueCollectionModeBox") as ComboBox;
            var intervalBox = settingsPage?.FindName("AutoQueueIntervalBox") as NumberBox;
            if (modeBox?.SelectedIndex != 1 || intervalBox?.Visibility != Visibility.Visible || intervalBox.Value != 30)
                throw new InvalidOperationException("Automatic queue settings binding failed");
            modeBox.SelectedIndex = 0;
            if (intervalBox.Visibility != Visibility.Collapsed) throw new InvalidOperationException("Manual mode interval visibility failed");
            CloseSettings(restoreFocus: false);
            await service.ChangeQueueAsync(r =>
            {
                r.ClearQueue();
                r.Upsert("text:" + HistoryRepository.Hash(System.Text.Encoding.UTF8.GetBytes("previous")), "text", "previous",
                    null, null, 0, 0, 0, null, "original", null, automatic: new(0, 30));
                r.Upsert("text:" + HistoryRepository.Hash(System.Text.Encoding.UTF8.GetBytes("current")), "text", "current",
                    null, null, 0, 0, 0, null, "original", null, automatic: new(31000, 30));
            });
            await RefreshQueueAsync();
            if (RestoreQueueButton.Visibility != Visibility.Visible || queueRows.Single().Title != "current")
                throw new InvalidOperationException("Previous queue recovery entry failed");
            await service.RestorePreviousQueueAsync();
            await RefreshQueueAsync();
            if (RestoreQueueButton.Visibility != Visibility.Collapsed || queueRows.Single().Title != "previous")
                throw new InvalidOperationException("Previous queue restore binding failed");
            await service.ChangeQueueAsync(r => r.ClearQueue());
        }
        finally { CloseSettings(restoreFocus: false); await service.SaveSettingsAsync(savedSettings); }
        SetQueueVisible(false);
        await RefreshAsync();
        if (HistoryContent.Visibility != Visibility.Visible || SearchBox.Visibility != Visibility.Visible)
            throw new InvalidOperationException("History navigation after queue failed");
    }
}
