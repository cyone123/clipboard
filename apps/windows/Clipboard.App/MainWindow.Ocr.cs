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
        command.Visibility = ocr.Availability != OcrAvailability.Disabled && command.Tag is HistorySummary { Kind: "image" }
            ? Visibility.Visible : Visibility.Collapsed;
        var send = menu.Items.OfType<MenuFlyoutItem>().First(item => item.Name == "SendFileMenuItem");
        send.Visibility = send.Tag is HistorySummary { Kind: "files" } ? Visibility.Visible : Visibility.Collapsed;
    }

    private async void ImageOcr_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not MenuFlyoutItem { Tag: HistorySummary { Kind: "image" } summary }
            || dialogOpen || pasting || ocr.Availability == OcrAvailability.Disabled) return;
        dialogOpen = true;
        try
        {
            var item = await LoadItemAsync(summary.Id);
            if (item is null) return;
            var text = await Task.Run(() => service.Repository.GetImageOcrText(item.Id));
            while (!quitting && ocr.Availability != OcrAvailability.Disabled)
            {
                if (text is null)
                {
                    if (ocr.Availability != OcrAvailability.Ready)
                    {
                        ShowStatus(ocr.Availability == OcrAvailability.Failed
                            ? "OCR 模型准备失败，请在设置中重试。"
                            : "正在准备 OCR 模型，请稍后重试。");
                        return;
                    }
                    ShowStatus("正在识别图片文字…");
                    text = await ocr.RecognizeAsync(item);
                    if (quitting || ocr.Availability == OcrAvailability.Disabled) return;
                    if (!await Task.Run(() => service.Repository.SaveImageOcrText(item, text)))
                    {
                        ShowStatus("该图片记录已删除或清理。");
                        return;
                    }
                    if (!string.IsNullOrEmpty(SearchBox.Text)) await RefreshAsync(preserveRows: true);
                }
                if (quitting || ocr.Availability == OcrAvailability.Disabled || !AppWindow.IsVisible) return;

                var action = await ShowImageOcrTextAsync(text);
                if (action == ContentDialogResult.Secondary)
                {
                    text = null;
                    continue;
                }
                if (action == ContentDialogResult.Primary)
                {
                    clipboard.WriteText(text);
                    ShowStatus("已复制识别出的文字。");
                }
                return;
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

    private async Task<ContentDialogResult> ShowImageOcrTextAsync(string text)
    {
        Notice.IsOpen = false;
        var dialog = new ContentDialog
        {
            XamlRoot = Root.XamlRoot,
            Title = "图片文字",
            Content = text.Length == 0 ? new TextBlock { Text = "未识别到文字。" } : CreateTextPreview(text),
            PrimaryButtonText = text.Length == 0 ? "" : "复制文字",
            SecondaryButtonText = ocr.Availability == OcrAvailability.Ready ? "重新识别" : "",
            CloseButtonText = "关闭"
        };
        return await ShowDialogAsync(dialog);
    }
}
