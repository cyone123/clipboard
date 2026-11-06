using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace Clip;

public sealed partial class MainWindow
{
    private bool resettingFilters;
    // Calendar dates are local days; use the offset at that day's midnight.
    private long? FilterStartMilliseconds => StartDateFilter.Date is { } date
        ? new DateTimeOffset(date.Date).ToUnixTimeMilliseconds() : null;

    private async void StartDateFilter_Changed(CalendarDatePicker sender, CalendarDatePickerDateChangedEventArgs args)
    {
        if (ready) await ApplyFiltersAsync();
    }

    private async void HideFavoritesFilter_Click(object sender, RoutedEventArgs e) => await ApplyFiltersAsync();

    private async Task ApplyFiltersAsync()
    {
        if (resettingFilters) return;
        UpdateFilterIndicator();
        HistoryList.SelectedItems.Clear();
        await RefreshAsync();
    }

    private void UpdateFilterIndicator()
    {
        var count = (TypeFilter.SelectedIndex > 0 ? 1 : 0) + (StartDateFilter.Date.HasValue ? 1 : 0)
            + (!favorites && HideFavoritesFilter.IsChecked == true ? 1 : 0);
        FilterButton.Content = count == 0 ? "筛选" : $"筛选 · {count}";
    }

    private async void ResetFilters_Click(object sender, RoutedEventArgs e) => await ResetFiltersAsync();

    private async Task ResetFiltersAsync()
    {
        resettingFilters = true;
        TypeFilter.SelectedIndex = 0;
        StartDateFilter.Date = null;
        HideFavoritesFilter.IsChecked = false;
        resettingFilters = false;
        await ApplyFiltersAsync();
    }

    private async Task CheckFiltersAsync()
    {
        await service.MutateAsync(r =>
        {
            var item = r.UpsertText("Filter smoke favorite", null);
            r.SetFavorite(new[] { item.Id }, true);
            r.UpsertText("Filter smoke history", null);
        });
        TypeFilter.SelectedIndex = 1;
        StartDateFilter.Date = DateTimeOffset.Now.AddDays(-1);
        HideFavoritesFilter.IsChecked = true;
        await ApplyFiltersAsync();
        if (rows.Count != 1 || rows[0].Item.Favorite || (string)FilterButton.Content != "筛选 · 3")
            throw new InvalidOperationException("History filters did not combine");
        favorites = true;
        SetQueueVisible(false);
        await RefreshAsync();
        if (rows.Count != 1 || !rows[0].Item.Favorite || TypeFilter.SelectedIndex != 1 || !StartDateFilter.Date.HasValue
            || HideFavoritesFilter.Visibility != Visibility.Collapsed || (string)FilterButton.Content != "筛选 · 2")
            throw new InvalidOperationException("Favorites did not share date/type or ignored the wrong filters");
        favorites = false;
        SetQueueVisible(false);
        await RefreshAsync();
        if (rows.Count != 1 || rows[0].Item.Favorite || HideFavoritesFilter.IsChecked != true)
            throw new InvalidOperationException("History did not retain hidden-favorites filter");
        StartDateFilter.Date = DateTimeOffset.Now.AddDays(1);
        await ApplyFiltersAsync();
        if (rows.Count != 0 || EmptyTitle.Text != "未找到匹配内容")
            throw new InvalidOperationException("Date filter empty state failed");
        await ResetFiltersAsync();
        if (rows.Count != 2 || (string)FilterButton.Content != "筛选")
            throw new InvalidOperationException("Reset did not restore history");
    }
}
