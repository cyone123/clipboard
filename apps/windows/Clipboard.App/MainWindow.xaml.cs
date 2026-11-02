using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Windowing;
using Windows.Graphics;
using Windows.System;

namespace Clip;

public sealed partial class MainWindow : Window
{
    private readonly Native host;
    private readonly ClipboardAccess clipboard;
    private readonly HistoryService service;
    private int searchVersion;
    private bool favorites;
    private bool ready;
    private bool dialogOpen;
    private bool pasting;

    public MainWindow()
    {
        InitializeComponent();
        Title = "Clip";
        ExtendsContentIntoTitleBar = true;
        SetTitleBar(TitleRegion);
        SystemBackdrop = new DesktopAcrylicBackdrop();
        AppWindow.Resize(new SizeInt32(480, 680));
        host = new Native(this);
        host.RememberTarget();
        clipboard = new ClipboardAccess(host.Hwnd);
        service = new HistoryService(clipboard, new HistoryRepository());
        var savedHotkey=service.Repository.GetSetting("hotkey");
        if (savedHotkey is {Length:1}) host.Rebind(3,(uint)savedHotkey[0]);
        host.ClipboardChanged += async () => await service.CaptureAsync();
        service.Changed += async () => { if (AppWindow.IsVisible) await RefreshAsync(); };
        service.Status += ShowStatus;
        RestoreBounds();
        AppWindow.Closing += (_, e) => { e.Cancel = true; HidePanel(); };
        ready = true;
        _ = RefreshAsync();
        if (!host.HotkeyRegistered) ShowStatus("Ctrl+Alt+V 已被占用，请在设置中更换快捷键。");
    }
    private HistoryItem? Selected => (HistoryList.SelectedItem as HistoryRow)?.Item;
    private async Task RefreshAsync()
    {
        if (!ready) return;
        var version = ++searchVersion;
        var query = SearchBox.Text;
        var kind = (TypeFilter.SelectedItem as ComboBoxItem)?.Tag?.ToString() ?? "";
        try
        {
            var items = await Task.Run(async () =>
            {
                var results=service.Repository.Search(query,kind,favorites);
                foreach(var image in results.Where(i=>i.BlobId is not null))
                    try{await service.Images.EnsureThumbnailAsync(image.BlobId!);}catch(Exception ex){Diagnostics.Log("thumbnail",ex);}
                return results;
            });
            if (version != searchVersion) return;
            var selectedId = Selected?.Id;
            var rows=items.Select(i=>new HistoryRow(i)).ToArray();
            HistoryList.ItemsSource = rows;
            HistoryList.SelectedItem = rows.FirstOrDefault(i => i.Item.Id == selectedId) ?? rows.FirstOrDefault();
            EmptyState.Visibility = items.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
            EmptyTitle.Text = query.Length > 0 ? "没有找到匹配内容" : favorites ? "把常用内容收藏在这里" : "你的剪贴板，有了记忆";
        }
        catch (Exception ex) { Diagnostics.Log("search", ex); ShowStatus("读取历史失败，请重试。"); }
    }
    internal void ShowPanel()
    {
        host.RememberTarget();
        ClampBounds();
        Activate();
        _ = RefreshAsync();
        SearchBox.Focus(FocusState.Programmatic);
    }
    internal void Toggle() { if (AppWindow.IsVisible) HidePanel(); else ShowPanel(); }
    private void HidePanel() { SaveBounds(); AppWindow.Hide(); }
    private void SaveBounds()
    {
        var p = AppWindow.Position; var s = AppWindow.Size;
        service.Repository.SetSetting("bounds", $"{p.X},{p.Y},{s.Width},{s.Height}");
    }
    private void RestoreBounds()
    {
        var values = service.Repository.GetSetting("bounds")?.Split(',');
        if (values?.Length == 4 && values.All(v => int.TryParse(v,out _)))
        {
            var n = values.Select(int.Parse).ToArray();
            AppWindow.MoveAndResize(new RectInt32(n[0],n[1],Math.Clamp(n[2],440,900),Math.Clamp(n[3],480,1100)));
        }
        else
        {
            var area = DisplayArea.GetFromWindowId(AppWindow.Id, DisplayAreaFallback.Primary).WorkArea;
            AppWindow.Move(new PointInt32(area.X+(area.Width-AppWindow.Size.Width)/2,area.Y+(area.Height-AppWindow.Size.Height)/2));
        }
        ClampBounds();
    }
    private void ClampBounds()
    {
        var area = DisplayArea.GetFromWindowId(AppWindow.Id, DisplayAreaFallback.Nearest).WorkArea;
        var s = AppWindow.Size; var p = AppWindow.Position;
        var w = Math.Min(s.Width,area.Width); var h = Math.Min(s.Height,area.Height);
        AppWindow.MoveAndResize(new RectInt32(Math.Clamp(p.X,area.X,area.X+area.Width-w),Math.Clamp(p.Y,area.Y,area.Y+area.Height-h),w,h));
    }
    private async void Search_TextChanged(AutoSuggestBox sender, AutoSuggestBoxTextChangedEventArgs args)
    {
        if (!ready) return;
        var version = ++searchVersion; await Task.Delay(100);
        if (version == searchVersion) await RefreshAsync();
    }
    private async void Filter_Changed(object sender, SelectionChangedEventArgs e) { if (ready) await RefreshAsync(); }
    private async void HistoryTab_Click(object sender, RoutedEventArgs e) { favorites=false; HistoryTab.IsChecked=true;FavoritesTab.IsChecked=false;await RefreshAsync(); }
    private async void FavoritesTab_Click(object sender, RoutedEventArgs e) { favorites=true;HistoryTab.IsChecked=false;FavoritesTab.IsChecked=true;await RefreshAsync(); }
    private void History_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (PasteButton is null) return;
        PasteButton.IsEnabled = CopyButton.IsEnabled = PreviewButton.IsEnabled = Selected is not null;
    }
    private void History_ItemClick(object sender, ItemClickEventArgs e) { HistoryList.SelectedItem=e.ClickedItem; }
    private async void Root_KeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (dialogOpen) return;
        if (e.Key == VirtualKey.Escape) { HidePanel();e.Handled=true; }
        if (e.Key is VirtualKey.Down or VirtualKey.Up && SearchBox.FocusState != FocusState.Unfocused)
        {
            var count = HistoryList.Items.Count;
            if (count > 0) { HistoryList.SelectedIndex=Math.Clamp(HistoryList.SelectedIndex+(e.Key==VirtualKey.Down?1:-1),0,count-1);HistoryList.ScrollIntoView(HistoryList.SelectedItem); }
            e.Handled=true;
        }
        if (e.Key == VirtualKey.Enter && Selected is not null) { e.Handled=true;await PasteAsync(); }
    }
    private async void Paste_Click(object sender, RoutedEventArgs e) => await PasteAsync();
    private async Task PasteAsync()
    {
        if (Selected is not { } item || pasting) return;
        pasting=true;
        try
        {
            await WriteAsync(item);
            HidePanel();
            if (!host.RestoreTarget()) { ShowPanel();ShowStatus("内容已复制；无法恢复目标窗口，请手动 Ctrl+V 粘贴。");return; }
            await Task.Delay(80);
            if (!await Native.RequestPasteAsync(host.Target)) { ShowPanel();ShowStatus("内容已复制；未能请求粘贴，请手动 Ctrl+V。"); }
            else { Notice.IsOpen=false; }
        }
        catch (Exception ex) { Diagnostics.Log("paste",ex);ShowStatus("写入剪贴板失败，请稍后重试。"); }
        finally { pasting=false; }
    }
    private async Task WriteAsync(HistoryItem item)
    {
        if(item.Kind=="image")
        {
            var data=await Task.Run(()=>service.Images.PrepareClipboardAsync(item));
            clipboard.WriteImage(data.Png,data.Dib);
        }
        else clipboard.WriteText(item.Text ?? "");
    }
    private async void Copy_Click(object sender, RoutedEventArgs e)
    {
        if (Selected is not {} item) return;
        try { await WriteAsync(item);ShowStatus("已复制到系统剪贴板。"); } catch(Exception ex) {Diagnostics.Log("copy",ex);ShowStatus("剪贴板暂时不可写，请重试。");}
    }
    private async void Preview_Click(object sender, RoutedEventArgs e)
    {
        if (Selected is not {} item || dialogOpen) return;
        dialogOpen=true;
        try
        {
            FrameworkElement preview;
            if(item.Kind=="image")
            {
                var data=await Task.Run(()=>service.Images.PrepareClipboardAsync(item));
                var bitmap=new Microsoft.UI.Xaml.Media.Imaging.BitmapImage();
                using var stream=new Windows.Storage.Streams.InMemoryRandomAccessStream();
                await stream.WriteAsync(System.Runtime.InteropServices.WindowsRuntime.WindowsRuntimeBufferExtensions.AsBuffer(data.Png));stream.Seek(0);await bitmap.SetSourceAsync(stream);
                preview=new Image {Source=bitmap,MaxHeight=380,Stretch=Stretch.Uniform};
            }
            else preview = new TextBox { Text=item.Text ?? item.Detail, IsReadOnly=true, TextWrapping=TextWrapping.Wrap, AcceptsReturn=true, MaxHeight=380, MinWidth=280 };
            var dialog = new ContentDialog { XamlRoot=Root.XamlRoot,Title=item.Kind=="image"?item.Detail:"内容预览",Content=new ScrollViewer {Content=preview},CloseButtonText="关闭" };
            await dialog.ShowAsync();
        }
        catch(Exception ex){Diagnostics.Log("preview",ex);ShowStatus("内容预览失败，原记录已保留。");}
        finally { dialogOpen=false; }
    }
    private void Pause_Click(object sender, RoutedEventArgs e)
    {
        service.Paused=!service.Paused;
        PauseIcon.Glyph=service.Paused?"\uE768":"\uE769";
        StatusText.Text=service.Paused?"○ 捕获已暂停 · 仍可查看历史":"● 本地保存 · 正在捕获";
    }
    private void ShowStatus(string text) { Notice.Message=text;Notice.IsOpen=true; }
    internal async void Settings_Click(object sender, RoutedEventArgs e)
    {
        if (dialogOpen) return;dialogOpen=true;
        try
        {
            var key = new ComboBox { Header="快捷键：Ctrl + Alt +", SelectedIndex=0, ItemsSource=new[]{"V","H","B","C","X","Z"},MinWidth=280 };
            var error = new TextBlock {TextWrapping=TextWrapping.Wrap};
            var panel = new StackPanel {Spacing=16};panel.Children.Add(key);panel.Children.Add(error);
            var dialog = new ContentDialog { XamlRoot=Root.XamlRoot,Title="快捷键设置",Content=panel,PrimaryButtonText="保存",CloseButtonText="取消" };
            dialog.PrimaryButtonClick += (_, args) =>
            {
                var letter=key.SelectedItem?.ToString() ?? "V";
                if (!host.Rebind(3,(uint)letter[0])) {args.Cancel=true;error.Text="快捷键已被占用，请选择其他按键。";return;}
                service.Repository.SetSetting("hotkey",letter);
            };
            var saved=service.Repository.GetSetting("hotkey");if(saved is not null)key.SelectedItem=saved;
            await dialog.ShowAsync();
        }
        finally {dialogOpen=false;}
    }
    private void Favorite_Click(object sender, RoutedEventArgs e) { }
    private void Delete_Click(object sender, RoutedEventArgs e) { }
    internal void Quit() { SaveBounds();host.Dispose();Application.Current.Exit(); }
}
