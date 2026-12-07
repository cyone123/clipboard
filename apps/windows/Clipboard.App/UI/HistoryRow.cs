using Microsoft.UI.Xaml;
using System.ComponentModel;

namespace Clip;

public sealed class HistoryRow(HistorySummary item) : INotifyPropertyChanged
{
    public HistorySummary Item { get; private set; } = item;
    public event PropertyChangedEventHandler? PropertyChanged;
    internal void Update(HistorySummary item)
    {
        if (Item == item) return;
        if (Item.Id != item.Id) throw new ArgumentException("Cannot change a history row's identity.", nameof(item));
        var oldTitle = Title; var oldAction = FavoriteActionText; var oldDetail = Detail; var oldTime = TimeLabel;
        var oldWidth = ThumbnailWidth; var oldHeight = ThumbnailHeight;
        Item = item;
        PropertyChanged?.Invoke(this, new(nameof(Item)));
        if (Title != oldTitle) PropertyChanged?.Invoke(this, new(nameof(Title)));
        if (FavoriteActionText != oldAction)
        {
            PropertyChanged?.Invoke(this, new(nameof(FavoriteActionText)));
            PropertyChanged?.Invoke(this, new(nameof(FavoriteVisibility)));
            PropertyChanged?.Invoke(this, new(nameof(UnfavoriteVisibility)));
        }
        if (Detail != oldDetail) PropertyChanged?.Invoke(this, new(nameof(Detail)));
        if (TimeLabel != oldTime) PropertyChanged?.Invoke(this, new(nameof(TimeLabel)));
        if (ThumbnailWidth != oldWidth) PropertyChanged?.Invoke(this, new(nameof(ThumbnailWidth)));
        if (ThumbnailHeight != oldHeight) PropertyChanged?.Invoke(this, new(nameof(ThumbnailHeight)));
    }
    public string Title => Item.Title;
    public Visibility FavoriteVisibility => Item.Favorite ? Visibility.Visible : Visibility.Collapsed;
    public Visibility UnfavoriteVisibility => Item.Favorite ? Visibility.Collapsed : Visibility.Visible;
    public Visibility TextVisibility => Item.Kind == "image" ? Visibility.Collapsed : Visibility.Visible;
    public string FavoriteActionText => Item.Favorite ? "取消收藏" : "收藏";
    public string Detail => Item.Detail;
    public string TimeLabel => Item.TimeLabel;
    public Visibility ImageVisibility => Item.Kind == "image" ? Visibility.Visible : Visibility.Collapsed;
    public Visibility QueueVisibility => Item.Kind == "files" ? Visibility.Collapsed : Visibility.Visible;
    private double ThumbnailScale => Math.Min(1d, Math.Min(256d / Math.Max(1, Item.Width), 120d / Math.Max(1, Item.Height)));
    public double ThumbnailWidth => Math.Max(1, Item.Width * ThumbnailScale);
    public double ThumbnailHeight => Math.Max(1, Item.Height * ThumbnailScale);
}
