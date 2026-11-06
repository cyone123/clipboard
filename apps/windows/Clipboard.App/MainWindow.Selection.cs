using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace Clip;

public sealed partial class MainWindow
{
    private bool multiSelecting;

    private void MultiSelect_Click(object sender, RoutedEventArgs e) => SetMultiSelecting(MultiSelectButton.IsChecked == true);

    private void SetMultiSelecting(bool enabled)
    {
        multiSelecting = enabled;
        MultiSelectButton.IsChecked = enabled;
        MultiSelectButton.Content = enabled ? "完成" : "多选";
        HistoryList.SelectedItems.Clear();
        HistoryList.SelectionMode = enabled ? ListViewSelectionMode.Multiple : ListViewSelectionMode.Extended;
        UpdateSelectionActions();
    }

    private void HistoryList_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (ready) UpdateSelectionActions();
    }

    private void UpdateSelectionActions()
    {
        SelectionActions.Visibility = SelectionCount.Visibility = multiSelecting ? Visibility.Visible : Visibility.Collapsed;
        var items = SelectedItems;
        SelectionCount.Text = $"已选 {items.Length} 项";
        DeleteSelectedButton.IsEnabled = FavoriteSelectedButton.IsEnabled = QueueSelectedButton.IsEnabled = items.Length > 0;
        FavoriteSelectedButton.Content = items.Length > 0 && items.All(i => i.Favorite) ? "取消收藏" : "收藏";
    }

    private async void DeleteSelected_Click(object sender, RoutedEventArgs e) => await DeleteAsync(SelectedItems);
    private async void FavoriteSelected_Click(object sender, RoutedEventArgs e) => await FavoriteAsync(SelectedItems);
    private async void QueueSelected_Click(object sender, RoutedEventArgs e) => await AddQueueAsync(SelectedItems.Select(i => i.Id).ToArray());

    private async Task CheckMultiSelectionAsync()
    {
        SetQueueVisible(false);
        await service.MutateAsync(r =>
        {
            r.Delete();
            for (var i = 0; i < 3; i++) r.UpsertText($"Multi-select {i}", null);
        });
        await RefreshAsync();
        SetMultiSelecting(true);
        await RefreshAsync();
        if (HistoryList.SelectionMode != ListViewSelectionMode.Multiple || SelectedItems.Length != 0
            || SelectionActions.Visibility != Visibility.Visible || DeleteSelectedButton.IsEnabled)
            throw new InvalidOperationException("Multi-selection entry selected an item or failed to update actions");
        HistoryList.SelectedItems.Add(rows[2]);
        HistoryList.SelectedItems.Add(rows[0]);
        var ids = SelectedItems.Select(i => i.Id).ToArray();
        if (!ids.SequenceEqual(new[] { rows[0].Item.Id, rows[2].Item.Id }) || SelectionCount.Text != "已选 2 项")
            throw new InvalidOperationException("Multi-selection did not retain display order or count");
        await FavoriteAsync(SelectedItems);
        await RefreshAsync(preserveRows: true);
        if (SelectedItems.Length != 2 || SelectedItems.Any(i => !i.Favorite) || (string)FavoriteSelectedButton.Content != "取消收藏")
            throw new InvalidOperationException("Batch favorite lost selection or action state");
        await service.MutateAsync(r => r.Delete(ids));
        await RefreshAsync(preserveRows: true);
        if (SelectedItems.Length != 0 || DeleteSelectedButton.IsEnabled)
            throw new InvalidOperationException("Removing selected rows selected an unrelated item");
        SetQueueVisible(true);
        if (multiSelecting || SelectionActions.Visibility != Visibility.Collapsed || MultiSelectButton.Visibility != Visibility.Collapsed)
            throw new InvalidOperationException("Queue navigation retained multi-selection controls");
        SetQueueVisible(false);
    }
}
