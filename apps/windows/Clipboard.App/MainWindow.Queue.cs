using System.Collections.ObjectModel;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace Clip;

public sealed partial class MainWindow
{
    private readonly ObservableCollection<PasteQueueRow> queueRows = new();
    private bool queueVisible;
    private bool queueOperation => runtime.QueueOperation || runtime.Pasting;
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
    private async Task<bool> QueueActionAsync(HistoryCommand command)
    {
        var result = await runtime.ExecuteQueueCommandAsync(command);
        await RefreshAsync(preserveRows: true);
        return result;
    }
    private async void RowQueue_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.Tag is HistorySummary item) await AddQueueAsync(new[] { item.Id });
    }
    private async Task AddQueueAsync(string[] ids)
    {
        if (ids.Length == 0) return;
        var added = await QueueActionAsync(new("queue.add",ids));
        // Explicit feedback because the user remains in the history tab.
        if (added && !queueVisible) ShowStatus("已将所选内容加入队列。");
    }

    private async void Collect_Click(object sender, RoutedEventArgs e) => await ToggleQueueCollectionAsync();
    internal async void ToggleQueueCollection() => await ToggleQueueCollectionAsync();
    private async Task ToggleQueueCollectionAsync()
    {
        await runtime.ToggleQueueCollectionAsync();
        await RefreshAsync();
    }
    internal void ShowQueue() { SetQueueVisible(true); _ = RefreshQueueAsync(); }
    internal async Task<bool?> ConfirmQueueCollectionAsync()
    {
        dialogOpen = true;
        try
        {
            var dialog = new ConfirmationDialog
            {
                XamlRoot = Root.XamlRoot, Title = "开始队列收集",
                Content = "继续向当前队列添加内容，或清空当前队列后重新收集。",
                PrimaryButtonText = "继续收集", SecondaryButtonText = "新建队列", CloseButtonText = "取消",
                DefaultButton = ContentDialogButton.Primary, DestructiveButton = ContentDialogButton.Secondary
            };
            var choice = await ShowDialogAsync(dialog, confirmation: true);
            return choice == ContentDialogResult.None ? null : choice == ContentDialogResult.Secondary;
        }
        finally { dialogOpen = false; }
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
            if (await ShowDialogAsync(dialog, confirmation: true) != ContentDialogResult.Primary) return;
        }
        finally { dialogOpen = false; }
        await QueueActionAsync(new("queue.clear"));
        host.UpdateTray();
    }
    internal async void BackQueue() => await QueueActionAsync(new("queue.back"));
    private async void RestorePreviousQueue_Click(object sender, RoutedEventArgs e) =>
        await QueueActionAsync(new("queue.restore"));
    private async void QueueRemove_Click(object sender, RoutedEventArgs e)
    { if ((sender as FrameworkElement)?.Tag is string id) await QueueActionAsync(new("queue.remove",[id])); }
    private async void QueueUp_Click(object sender, RoutedEventArgs e) => await MoveQueueAsync(sender, -1);
    private async void QueueDown_Click(object sender, RoutedEventArgs e) => await MoveQueueAsync(sender, 1);
    private async Task MoveQueueAsync(object sender, int delta)
    {
        if ((sender as FrameworkElement)?.Tag is not string id) return;
        var ids = queueRows.Select(r => r.Id).ToList(); var index = ids.IndexOf(id); var target = index + delta;
        if (index < 0 || target < 0 || target >= ids.Count) return;
        (ids[index], ids[target]) = (ids[target], ids[index]);
        var revision = queueRevision;
        await QueueActionAsync(new("queue.reorder",ids.ToArray(),Revision:revision));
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
        await QueueActionAsync(new("queue.reorder",ids.ToArray(),Revision:revision));
    }

    internal async void PasteQueueNext() => await PasteQueueNextAsync();
    private async Task PasteQueueNextAsync()
    {
        await runtime.PasteQueueNextAsync();
        await RefreshAsync();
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
