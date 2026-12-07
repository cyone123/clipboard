using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Windows.Foundation;
using Windows.Graphics.Imaging;

namespace Clip;

public sealed partial class MainWindow
{
    private async Task CheckQueueAndConfirmationLayoutAsync()
    {
        await service.MutateAsync(r =>
        {
            for (var i = 0; i < 40; i++) r.UpsertText($"Queue scroll check {i}", null);
        });
        await RefreshAsync(preserveRows: true);
        for (var attempt = 0; rows.Count <= 20 && attempt < 10; attempt++) await Task.Delay(40);
        if (rows.Count <= 20)
            throw new InvalidOperationException($"The scroll test could not load history rows ({rows.Count}, panel hidden: {panelHidden})");
        HistoryList.UpdateLayout();
        var scroll = FindVisual<ScrollViewer>(HistoryList)!;
        scroll.ChangeView(null, scroll.ScrollableHeight / 2, null, disableAnimation: true);
        await Task.Delay(60);
        var offset = scroll.VerticalOffset;
        var row = rows[20];
        await AddQueueAsync([row.Item.Id]);
        await Task.Delay(60);
        if (offset <= 0 || Math.Abs(scroll.VerticalOffset - offset) > 1 || !ReferenceEquals(rows[20], row))
            throw new InvalidOperationException("Adding a history item scrolled or rebuilt the history list");

        using var bitmap = new SoftwareBitmap(BitmapPixelFormat.Bgra8, 32, 16, BitmapAlphaMode.Premultiplied);
        var asset = await service.Images.ImportAsync(await ImageStore.EncodeAsync(bitmap, BitmapEncoder.PngEncoderId), "PNG");
        await service.MutateAsync(r =>
        {
            var image = r.Upsert("image:" + asset.Hash, "image", null, asset.Hash, asset.Mime, asset.Width, asset.Height,
                asset.Bytes, asset.Format, asset.Representation, null);
            r.AddToQueue([image.Id]);
            r.Delete([image.Id]);
        });
        SetQueueVisible(true);
        await RefreshQueueAsync();
        await CheckQueuePreviewAsync();
        SetQueueVisible(false);
        await RefreshAsync();
        SetQueueVisible(true);
        await RefreshQueueAsync();
        await CheckQueuePreviewAsync();

        await CheckConfirmationOrderAsync(includeSecondary: false);
        await CheckConfirmationOrderAsync(includeSecondary: true);
    }

    private async Task CheckQueuePreviewAsync()
    {
        Image? preview = null;
        for (var attempt = 0; attempt < 10; attempt++)
        {
            await Task.Delay(40);
            preview = FindVisual<Image>(QueueList, "QueuePreviewImage");
            if (preview?.Source is not null)
            {
                if (preview is { Width: 32, Height: 16 }) return;
                break;
            }
        }
        throw new InvalidOperationException($"Queue image preview failed: rows {queueRows.Count}, image {preview?.Width}x{preview?.Height}, source {preview?.Source is not null}");
    }

    private async Task CheckConfirmationOrderAsync(bool includeSecondary)
    {
        var dialog = new ConfirmationDialog
        {
            XamlRoot = Root.XamlRoot, Title = "确认操作？", Content = "按钮顺序测试",
            CloseButtonText = "取消", PrimaryButtonText = "确认", SecondaryButtonText = includeSecondary ? "其他操作" : "",
            DefaultButton = includeSecondary ? ContentDialogButton.Primary : ContentDialogButton.Close,
            DestructiveButton = includeSecondary ? ContentDialogButton.Secondary : ContentDialogButton.Primary
        };
        var opened = new TaskCompletionSource();
        dialog.Opened += (_, _) => opened.TrySetResult();
        var result = dialog.ShowConfirmationAsync();
        try
        {
            await opened.Task.WaitAsync(TimeSpan.FromSeconds(5));
            dialog.UpdateLayout();
            double Center(string name)
            {
                var button = FindVisual<Button>(dialog, name) ?? throw new InvalidOperationException($"Missing dialog button {name}");
                return button.TransformToVisual(dialog).TransformPoint(new Point(button.ActualWidth / 2, 0)).X;
            }
            var left = Center("CloseButton");
            var right = Center("PrimaryButton");
            if (left >= right || includeSecondary && (Center("SecondaryButton") <= left || Center("SecondaryButton") >= right))
                throw new InvalidOperationException("Confirmation buttons are out of order");
            var destructive = FindVisual<Button>(dialog, includeSecondary ? "SecondaryButton" : "PrimaryButton");
            if (!accessibility.HighContrast
                && (destructive?.Background is not SolidColorBrush brush || brush.Color != Windows.UI.Color.FromArgb(255, 180, 35, 24)))
                throw new InvalidOperationException("Destructive confirmation button is not red");
            if (!ConfirmationLayer.Children.Contains(dialog) || ConfirmationLayer.Background is null
                || ConfirmationLayer.Visibility != Visibility.Visible)
                throw new InvalidOperationException("Confirmation backdrop cannot receive outside clicks");
        }
        finally { dialog.Hide(); }
        if (await result != ContentDialogResult.None) throw new InvalidOperationException("Closing a confirmation dialog confirmed the action");
        if (ConfirmationLayer.Children.Count != 0 || ConfirmationLayer.Visibility != Visibility.Collapsed)
            throw new InvalidOperationException("Closing a confirmation dialog left its backdrop visible");
    }

    private static T? FindVisual<T>(DependencyObject parent, string? name = null) where T : FrameworkElement
    {
        if (parent is T match && (name is null || match.Name == name)) return match;
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(parent); i++)
            if (FindVisual<T>(VisualTreeHelper.GetChild(parent, i), name) is { } child) return child;
        return null;
    }
}
