using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Media.Imaging;

namespace Clip;

public sealed class HistoryRow(HistorySummary item)
{
    public HistorySummary Item { get; } = item;
    public string Title => (Item.Favorite ? "★  " : "") + Item.Title;
    public string FavoriteActionText => Item.Favorite ? "取消收藏" : "收藏";
    public string Detail => Item.Detail + $" · 复制 {Item.CopyCount} 次";
    public string TimeLabel => Item.TimeLabel;
    public Visibility ImageVisibility => Item.Kind == "image" ? Visibility.Visible : Visibility.Collapsed;
    public BitmapImage? Thumbnail { get; } = item.BlobId is { } hash && File.Exists(Path.Combine(HistoryRepository.DataDirectory, "thumbs", hash + ".png"))
        ? new BitmapImage(new Uri(Path.Combine(HistoryRepository.DataDirectory, "thumbs", hash + ".png"))) : null;
}
