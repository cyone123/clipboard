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
        Item = item;
        PropertyChanged?.Invoke(this, new(nameof(Item)));
        if (Title != oldTitle) PropertyChanged?.Invoke(this, new(nameof(Title)));
        if (FavoriteActionText != oldAction) PropertyChanged?.Invoke(this, new(nameof(FavoriteActionText)));
        if (Detail != oldDetail) PropertyChanged?.Invoke(this, new(nameof(Detail)));
        if (TimeLabel != oldTime) PropertyChanged?.Invoke(this, new(nameof(TimeLabel)));
    }
    public string Title => (Item.Favorite ? "★  " : "") + Item.Title;
    public string FavoriteActionText => Item.Favorite ? "取消收藏" : "收藏";
    public string Detail => Item.Detail;
    public string TimeLabel => Item.TimeLabel;
    public Visibility ImageVisibility => Item.Kind == "image" ? Visibility.Visible : Visibility.Collapsed;
    private double ThumbnailScale => Math.Min(1d, Math.Min(256d / Math.Max(1, Item.Width), 120d / Math.Max(1, Item.Height)));
    public double ThumbnailWidth => Math.Max(1, Item.Width * ThumbnailScale);
    public double ThumbnailHeight => Math.Max(1, Item.Height * ThumbnailScale);
}
