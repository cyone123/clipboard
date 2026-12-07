using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace Clip;

public sealed partial class MainWindow
{
    private static readonly HttpClient OcrHttp = new();
    private readonly ImageOcrService ocr;

    private void HistoryMenu_Opening(object sender, object args)
    {
        if (sender is not MenuFlyout menu) return;
        var command = menu.Items.OfType<MenuFlyoutItem>().First(item => item.Name == "ImageOcrMenuItem");
        command.Visibility = ocr.Availability == OcrAvailability.Ready && command.Tag is HistorySummary { Kind: "image" }
            ? Visibility.Visible : Visibility.Collapsed;
    }

    private async void ImageOcr_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not MenuFlyoutItem { Tag: HistorySummary { Kind: "image" } summary }
            || dialogOpen || pasting || ocr.Availability != OcrAvailability.Ready) return;
        dialogOpen = true;
        try
        {
            var item = await LoadItemAsync(summary.Id);
            if (item is null) return;
            ShowStatus("正在识别图片文字…");
            var text = await ocr.RecognizeAsync(item);
            if (quitting || ocr.Availability != OcrAvailability.Ready) return;
            if (text.Length == 0) { ShowStatus("未识别到文字。"); return; }
            if (!AppWindow.IsVisible) return;
            Notice.IsOpen = false;
            var dialog = new ContentDialog
            {
                XamlRoot = Root.XamlRoot,
                Title = "图片文字识别",
                Content = CreateTextPreview(text),
                PrimaryButtonText = "复制文字",
                CloseButtonText = "关闭"
            };
            if (await dialog.ShowAsync() == ContentDialogResult.Primary)
            {
                clipboard.WriteText(text);
                ShowStatus("已复制识别出的文字。");
            }
        }
        catch (OperationCanceledException) { Notice.IsOpen = false; }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            ShowStatus("找不到原始图片，无法识别文字。");
        }
        catch (Exception ex)
        {
            Diagnostics.Log("ocr-recognize", ex);
            ShowStatus("图片文字识别或复制失败，请重试。");
        }
        finally { dialogOpen = false; }
    }
}
