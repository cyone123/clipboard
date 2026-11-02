using Microsoft.UI.Xaml;

namespace Clip;

public sealed class HistoryRow(HistorySummary item)
{
    public HistorySummary Item { get; } = item;
    public string Title => (Item.Favorite ? "★  " : "") + Item.Title;
    public string FavoriteActionText => Item.Favorite ? "取消收藏" : "收藏";
    public string Detail => Item.Detail + $" · 复制 {Item.CopyCount} 次";
    public string TimeLabel => Item.TimeLabel;
    public Visibility ImageVisibility => Item.Kind == "image" ? Visibility.Visible : Visibility.Collapsed;
    private double ThumbnailScale => Math.Min(1d, Math.Min(256d / Math.Max(1, Item.Width), 120d / Math.Max(1, Item.Height)));
    public double ThumbnailWidth => Math.Max(1, Item.Width * ThumbnailScale);
    public double ThumbnailHeight => Math.Max(1, Item.Height * ThumbnailScale);
}
