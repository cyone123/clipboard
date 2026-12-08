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
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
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
