using System.Security.Cryptography;
using Clip.Lan;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Automation.Provider;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;

namespace Clip;

public sealed partial class MainWindow
{
    internal async Task FileTransferCheckAsync()
    {
        var network = lan ?? throw new InvalidOperationException("Isolated LAN did not initialize.");
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var token = timeout.Token;
        await network.EnableDirect();
        var directory = Directory.CreateDirectory(Path.Combine(HistoryRepository.DataDirectory, "received"));
        network.Files.DefaultDirectory = directory.FullName;
        using var android = new DeviceIdentity(Protocol.Id(), "Isolated Android", ECDsa.Create(ECCurve.NamedCurves.nistP256));
        service.Repository.SavePeer(new(android.Hello, null));
        using var connection = new FileTransferConnection(android, new(network.Identity.Hello, $"https://127.0.0.1:{network.Identity.Hello.ListenPort}/"));
        var file = new FileInvite(Protocol.Id(), "invitation-check.txt", 4);
        await connection.Call<FileTransferInfo>("offer", file, token);
        AppWindow.Show(activateWindow: false);
        while (TransferButton.ActualWidth == 0 || TransferIndicator.Visibility != Visibility.Visible)
            await Task.Delay(40, token);
        if (TransferButton.ActualWidth != SettingsButton.ActualWidth || TransferButton.ActualHeight != SettingsButton.ActualHeight)
            throw new InvalidOperationException("Transfer and settings button sizes differ.");
        var panel = ShowTransfers(null);

        Invoke(await WaitForButton(file.Name, prefix: true));
        await WaitForButton("拒绝");
        Invoke(await WaitForButton("返回"));
        Invoke(await WaitForButton(file.Name, prefix: true));
        Invoke(await WaitForButton("接受"));
        while (network.Files.Rows.Single(x => x.File.Id == file.Id).State != "accepted")
            await Task.Delay(40, token);
        while (TransferIndicator.Visibility != Visibility.Collapsed)
            await Task.Delay(40, token);
        Invoke(await WaitForButton("关闭"));
        await panel.WaitAsync(token);

        var items=Enumerable.Range(0,120).Select(index=>new BatchItem(Protocol.Id(),"file",$"文件-{index:D3}-"+new string('长',100)+".txt",1048576)).ToArray();
        var batch=network.Files.Batch.Server.Offer(network.Files.LocalId,android.Hello.DeviceId,
            BatchContract.Summary(Protocol.Id(),items),items,_=>new MemoryStream());
        network.Files.Batch.Server.Accept(batch.Task.Id);
        network.Files.Batch.Server.LocalResult(batch.Task.Id,new(items[0].Id,"transferring",65536));
        panel=ShowTransfers(batch.Task.Id);
        ListView? detailList=null;
        while(detailList is null) {
            detailList=VisualTreeHelper.GetOpenPopupsForXamlRoot(Root.XamlRoot)
                .Select(popup=>popup.Child is {} child?FindVisual<ListView>(child):null)
                .FirstOrDefault(view=>view?.Items.Count==items.Length&&view.ActualHeight>0);
            if(detailList is null)await Task.Delay(40,token);
        }
        detailList.ScrollIntoView(detailList.Items[80],ScrollIntoViewAlignment.Leading);
        while(detailList.ContainerFromIndex(80) is null)await Task.Delay(40,token);
        await Task.Delay(100,token);
        var source=detailList.ItemsSource;
        var row=detailList.Items[80];var container=detailList.ContainerFromIndex(80);
        var scroll=FindVisual<ScrollViewer>(detailList)??throw new InvalidOperationException("Missing batch list scroller.");
        var offset=scroll.VerticalOffset;var width=detailList.ActualWidth;var height=detailList.ActualHeight;
        var position=detailList.TransformToVisual(Root).TransformPoint(new Windows.Foundation.Point());
        await Task.Delay(1400,token);
        RequireStableBatchList();
        network.Files.Batch.Server.LocalResult(batch.Task.Id,new(items[80].Id,"transferring",524288));
        await Task.Delay(700,token);
        RequireStableBatchList();
        network.Files.Batch.Server.LocalResult(batch.Task.Id,new(items[0].Id,"saved",1048576));
        network.Files.Batch.Server.LocalResult(batch.Task.Id,new(items[80].Id,"saved",1048576,SavedPath:@"C:\received\"+items[80].Path));
        await Task.Delay(700,token);
        RequireStableBatchList();
        var text=FindVisual<TextBlock>(detailList.ContainerFromIndex(80));
        if(text?.Text.Contains("已保存",StringComparison.Ordinal)!=true)
            throw new InvalidOperationException("Batch row status did not update in place.");
        Invoke(await WaitForButton("返回"));Invoke(await WaitForButton("关闭"));await panel.WaitAsync(token);
        network.Files.Batch.Server.Decision(batch.Task.Id,"cancel");

        void RequireStableBatchList()
        {
            var current=detailList.TransformToVisual(Root).TransformPoint(new Windows.Foundation.Point());
            if(!ReferenceEquals(source,detailList.ItemsSource)||!ReferenceEquals(row,detailList.Items[80]))
                throw new InvalidOperationException("Batch detail refresh replaced the list source or row identity.");
            if(!ReferenceEquals(container,detailList.ContainerFromIndex(80))||Math.Abs(offset-scroll.VerticalOffset)>0.5)
                throw new InvalidOperationException("Batch detail refresh rebuilt visible rows or reset scroll position.");
            if(Math.Abs(width-detailList.ActualWidth)>0.5||Math.Abs(height-detailList.ActualHeight)>0.5||Math.Abs(position.X-current.X)>0.5||Math.Abs(position.Y-current.Y)>0.5)
                throw new InvalidOperationException("Batch detail progress changed the dialog layout.");
        }


        async Task<Button> WaitForButton(string label, bool prefix = false)
        {
            while (!panel.IsCompleted)
            {
                foreach (var popup in VisualTreeHelper.GetOpenPopupsForXamlRoot(Root.XamlRoot))
                {
                    if (popup.Child is { } child && FindButton(child, label, prefix) is { } button) return button;
                }
                await Task.Delay(40, token);
            }
            throw new InvalidOperationException($"Transfer dialog closed before showing '{label}'.");
        }
    }

    private static T? FindVisual<T>(DependencyObject? root) where T:DependencyObject
    {
        if(root is T match)return match;
        if(root is null)return null;
        for(var i=0;i<VisualTreeHelper.GetChildrenCount(root);i++)
            if(FindVisual<T>(VisualTreeHelper.GetChild(root,i)) is {} child)return child;
        return null;
    }

    private static Button? FindButton(DependencyObject root, string label, bool prefix)
    {
        if (root is Button { IsEnabled: true, Visibility: Visibility.Visible } button)
        {
            var content = button.Content is TextBlock text ? text.Text : button.Content as string;
            if (prefix ? content?.StartsWith(label, StringComparison.Ordinal) == true : content == label) return button;
        }
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++)
        {
            if (FindButton(VisualTreeHelper.GetChild(root, i), label, prefix) is { } child) return child;
        }
        return null;
    }

    private static void Invoke(Button button) =>
        ((IInvokeProvider)new ButtonAutomationPeer(button).GetPattern(PatternInterface.Invoke)).Invoke();
}
