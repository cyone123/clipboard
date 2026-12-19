using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Animation;
using Microsoft.UI.Windowing;
using Windows.Graphics;
using Windows.System;
using System.Collections.ObjectModel;

namespace Clip;

public sealed partial class MainWindow : Window
{
    private readonly DesktopRuntime runtime;
    private readonly Native host;
    private readonly IClipboardWriter clipboard;
    private readonly HistoryService service;
    private readonly LanManager? lan;
    private readonly WebDavManager? webdav;
    private readonly ThumbnailPresenter thumbnails;
    private int searchVersion;
    private Task panelRefresh = Task.CompletedTask;
    private const int PageSize = 100;
    private const int MaxResidentRows = 300;
    private int nextOffset;
    private bool favorites;
    private bool ready;
    private bool dialogOpen;
    private bool pasting;
    private SettingsPage? settingsPage;
    private SettingsPage? cachedSettingsPage;
    private readonly ObservableCollection<HistoryRow> rows = new();
    private readonly Windows.UI.ViewManagement.AccessibilitySettings accessibility = new();
    private bool quitting;
    private bool panelHidden;
    private readonly Microsoft.UI.Dispatching.DispatcherQueueTimer idleReleaseTimer;
    internal bool CommandsBlocked => dialogOpen || queueDragging || pasting || quitting;
    internal bool SettingsOpen => settingsPage is not null;
    internal bool HasPendingOperation => uiOperations > 0 || CommandsBlockedWithoutClosing || cachedSettingsPage?.HasPendingOperation == true;
    private int uiOperations;
    private sealed class UiOperation : IDisposable
    {
        private readonly MainWindow window;
        internal UiOperation(MainWindow window) { this.window = window; window.uiOperations++; }
        public void Dispose() { window.uiOperations--; _ = window.runtime.ReleasePanelIfDueAsync(); }
    }
    private IDisposable TrackUiOperation() => new UiOperation(this);
    private bool CommandsBlockedWithoutClosing => dialogOpen || queueDragging || pasting || pickingTransferFolder;

    internal bool CapturePaused => service?.Paused ?? false;

    internal MainWindow(DesktopRuntime runtime)
    {
        UiStartupTrace.Mark("window-start");
        this.runtime = runtime;
        host = runtime.Host;
        clipboard = runtime.Clipboard;
        service = runtime.Service;
        lan = runtime.Lan;
        webdav = runtime.WebDav;
        InitializeComponent();
        UiStartupTrace.Mark("window-xaml");
        idleReleaseTimer = DispatcherQueue.CreateTimer();
        idleReleaseTimer.Interval = TimeSpan.FromSeconds(15);
        idleReleaseTimer.IsRepeating = false;
        idleReleaseTimer.Tick += IdleRelease_Tick;
        Title = "Clip";
        ExtendsContentIntoTitleBar = true;
        SetTitleBar(TitleRegion);
        AppWindow.Resize(new SizeInt32(480, 680));
        AppWindow.IsShownInSwitchers = false;
        if (AppWindow.Presenter is OverlappedPresenter presenter) { presenter.IsMinimizable = false; presenter.IsMaximizable = false; }
        host.AttachPanel(WinRT.Interop.WindowNative.GetWindowHandle(this));
        AppWindow.Resize(new SizeInt32((int)(480 * host.Scale), (int)(680 * host.Scale)));
        ocr = new ImageOcrService(new OcrModelStore(Path.Combine(HistoryRepository.DataDirectory, "ocr", "ppocr-v5-rapidocr-3.10.0"), OcrHttp), service.Images);
        ocr.SetEnabled(service.Settings.OcrEnabled);
        thumbnails = new ThumbnailPresenter((hash, bytes) => Task.Run(() => service.EnsureDisplayImageAsync(hash, bytes)));
        ApplyAppearance();
        UiStartupTrace.Mark("window-appearance");
        runtime.Changed += RuntimeChanged;
        runtime.TransfersChanged += UpdateTransfers;
        runtime.StatusChanged += ShowStatus;
        host.AppearanceChanged += AppearanceChanged;
        UpdateTransfers();
        Root.Loaded += Root_Loaded;
        HistoryList.ItemsSource = rows;
        HistoryList.AddHandler(UIElement.TappedEvent, new TappedEventHandler(HistoryList_Tapped), handledEventsToo: true);
        QueueList.ItemsSource = queueRows;
        RestoreBounds();
        AppWindow.Closing += Panel_Closing;
        Activated += Panel_Activated;
        ready = true;
        if (runtime.Status is { } status) ShowStatus(status);
        UiStartupTrace.Mark("window-ready");
    }
    private void IdleRelease_Tick(Microsoft.UI.Dispatching.DispatcherQueueTimer sender, object args) => ReleaseHiddenRows();
    private void Panel_Closing(AppWindow sender, AppWindowClosingEventArgs args)
    {
        if (quitting) return;
        args.Cancel = true;
        HidePanel();
    }
    private void Panel_Activated(object sender, WindowActivatedEventArgs args)
    {
        if (!quitting && args.WindowActivationState == WindowActivationState.Deactivated)
            DispatcherQueue.TryEnqueue(DismissIfInactive);
    }
    private HistorySummary? Selected => HistoryList.SelectedItems.Count == 1 ? (HistoryList.SelectedItems[0] as HistoryRow)?.Item : null;
    private HistorySummary[] SelectedItems => rows.Where(r => HistoryList.SelectedItems.Contains(r)).Select(r => r.Item).ToArray();
    private async Task RefreshAsync(bool append = false, bool preserveRows = false)
    {
        if (!ready) return;
        await service.Ready;
        if (panelHidden || quitting || settingsPage is not null) return;
        if (queueVisible) { await RefreshQueueAsync(); return; }
        var version = ++searchVersion;
        var query = SearchBox.Text;
        var kind = (TypeFilter.SelectedItem as ComboBoxItem)?.Tag?.ToString() ?? "";
        var onlyFavorites = favorites;
        var since = FilterStartMilliseconds;
        var hideFavorites = HideFavoritesFilter.IsChecked == true && !onlyFavorites;
        var offset = append ? nextOffset : preserveRows ? Math.Max(0, nextOffset - rows.Count) : 0;
        var limit = preserveRows ? Math.Max(PageSize, rows.Count) : PageSize;
        LoadMoreButton.IsEnabled = false;
        try
        {
            var items = await Task.Run(() => service.Repository.SearchSummaries(query, kind, onlyFavorites, limit, offset, since, hideFavorites));
            if (version != searchVersion) return;
            var selectedIds = SelectedItems.Select(i => i.Id).ToHashSet();
            if (preserveRows && !append) ReconcileHistoryRows(items);
            else
            {
                if (!append) { thumbnails.Reset(clearCache: false); rows.Clear(); }
                var existing = rows.Select(r => r.Item.Id).ToHashSet();
                foreach (var item in items) if (existing.Add(item.Id)) rows.Add(new HistoryRow(item));
            }
            nextOffset = offset + items.Count;
            var selectionRemoved = false;
            while (rows.Count > MaxResidentRows)
            {
                selectionRemoved |= HistoryList.SelectedItems.Contains(rows[0]);
                rows.RemoveAt(0);
            }
            if (selectionRemoved) ShowStatus("已加载更早的历史，部分先前选择已移出当前列表。");
            RecentButton.Visibility = nextOffset > rows.Count ? Visibility.Visible : Visibility.Collapsed;
            if (!append) foreach (var row in rows.Where(r => selectedIds.Contains(r.Item.Id)))
                if (!HistoryList.SelectedItems.Contains(row)) HistoryList.SelectedItems.Add(row);
            if (!multiSelecting && HistoryList.SelectedItems.Count == 0 && rows.Count > 0) HistoryList.SelectedItem = rows[0];
            UpdateSelectionActions();
            LoadMoreButton.Visibility = items.Count == limit ? Visibility.Visible : Visibility.Collapsed;
            EmptyState.Visibility = rows.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
            var filtered = query.Length > 0 || kind.Length > 0 || since.HasValue || hideFavorites;
            EmptyTitle.Text = filtered ? "未找到匹配内容" : onlyFavorites ? "暂无收藏内容" : "暂无历史记录";
            UiStartupTrace.Mark("history-bound");
            EmptyDescription.Text = filtered ? "请调整搜索关键词或筛选条件。"
                : onlyFavorites ? "点击记录右侧的星形按钮即可添加收藏。"
                : service.Paused ? "捕获已暂停，可在设置中恢复。"
                : "复制的文本和图片将自动保存到历史记录。";
        }
        catch (Exception ex) { Diagnostics.Log("search", ex); ShowStatus("读取历史失败，请重试。"); }
        finally { if (version == searchVersion) LoadMoreButton.IsEnabled = true; }
    }
    private void ReconcileHistoryRows(IReadOnlyList<HistorySummary> items)
    {
        // Preserve unchanged row instances so ListView can animate the gap closing
        // instead of replaying the entrance animation for every remaining item.
        var ids = items.Select(item => item.Id).ToHashSet();
        for (var i = rows.Count - 1; i >= 0; i--)
            if (!ids.Contains(rows[i].Item.Id)) rows.RemoveAt(i);
        for (var i = 0; i < items.Count; i++)
        {
            var index = i;
            while (index < rows.Count && rows[index].Item.Id != items[i].Id) index++;
            if (index == rows.Count) rows.Insert(i, new HistoryRow(items[i]));
            else
            {
                if (index != i) rows.Move(index, i);
                var favoriteChanged = rows[i].Item.Favorite != items[i].Favorite;
                rows[i].Update(items[i]);
                if (favoriteChanged && !favorites) AnimateFavoriteFeedback(rows[i]);
            }
        }
    }
    private void AnimateFavoriteFeedback(HistoryRow row)
    {
        if (panelHidden || !new Windows.UI.ViewManagement.UISettings().AnimationsEnabled
            || HistoryList.ContainerFromItem(row) is not ListViewItem container
            || container.ContentTemplateRoot is not Border card
            || card.RenderTransform is not TranslateTransform transform) return;
        StopFavoriteFeedback(card);
        var motion = new DoubleAnimationUsingKeyFrames { Duration = TimeSpan.FromMilliseconds(260) };
        foreach (var (milliseconds, y) in new[] { (0, 0d), (85, -3d), (175, 0.6d), (260, 0d) })
            motion.KeyFrames.Add(new EasingDoubleKeyFrame
            {
                KeyTime = KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(milliseconds)), Value = y,
                EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
            });
        Storyboard.SetTarget(motion, transform); Storyboard.SetTargetProperty(motion, "Y");
        var storyboard = new Storyboard { FillBehavior = FillBehavior.Stop };
        storyboard.Children.Add(motion);
        card.Resources["FavoriteFeedback"] = storyboard;
        storyboard.Begin();
    }
    private static void StopFavoriteFeedback(Border card)
    {
        if (card.Resources.TryGetValue("FavoriteFeedback", out var value) && value is Storyboard storyboard)
        { storyboard.Stop(); card.Resources.Remove("FavoriteFeedback"); }
    }
    private void HistoryCard_Unloaded(object sender, RoutedEventArgs e) => StopFavoriteFeedback((Border)sender);
    private async void LoadMore_Click(object sender, RoutedEventArgs e) => await RefreshAsync(true);
    private async void Recent_Click(object sender, RoutedEventArgs e) => await RefreshAsync();
    internal void ShowPanel()
    {
        if (quitting || runtime.Quitting) return;
        host.RememberTarget();
        runtime.PanelShown();
        idleReleaseTimer.Stop();
        panelHidden = false;
        ClampBounds();
        Activate();
        host.BringPanelToFront();
        UiStartupTrace.Mark("panel-visible");
        panelRefresh = RefreshAsync();
        if (settingsPage is null) FocusCurrentList();
        else settingsPage.FocusBack();
        DispatcherQueue.TryEnqueue(RefreshRealizedThumbnails);
    }
    internal void Toggle() { if (AppWindow.IsVisible && host.IsPanelForeground) HidePanel(); else ShowPanel(); }
    internal void HidePanel()
    {
        if (!AppWindow.IsVisible) return;
        SaveBounds(); AppWindow.Hide(); host.ReleaseTopmost();
        panelHidden = true;
        if (cachedSettingsPage?.HasPendingOperation != true) CloseSettings(restoreFocus: false);
        thumbnails.Reset(clearCache: false);
        ++searchVersion; // Discard both pending queries and search debounce callbacks.
        idleReleaseTimer.Start();
        runtime.PanelHidden();
    }
    private void ReleaseHiddenRows()
    {
        if (!panelHidden || AppWindow.IsVisible || quitting) return;
        ++searchVersion;
        thumbnails.Reset(clearCache: true);
        HistoryList.SelectedItems.Clear();
        rows.Clear();
        queueRows.Clear();
        nextOffset = 0;
        RecentButton.Visibility = Visibility.Collapsed;
        LoadMoreButton.Visibility = Visibility.Collapsed;
    }
    private void Thumbnail_Loaded(object sender, RoutedEventArgs e) => UpdateThumbnailVisibility((Image)sender);
    private void Root_Loaded(object sender, RoutedEventArgs e)
    {
        UiStartupTrace.Mark("root-loaded");
        Root.Loaded -= Root_Loaded;
        Root.XamlRoot.Changed += XamlRoot_Changed;
        RefreshRealizedThumbnails();
    }
    private void XamlRoot_Changed(XamlRoot sender, XamlRootChangedEventArgs args) => RefreshRealizedThumbnails();
    private async void RuntimeChanged()
    {
        if (!quitting && AppWindow.IsVisible) await RefreshAsync(preserveRows: true);
    }
    private void AppearanceChanged() => DispatcherQueue.TryEnqueue(() => { if (!quitting) ApplyAppearance(); });
    private void Thumbnail_Unloaded(object sender, RoutedEventArgs e) => thumbnails?.Hide((Image)sender);
    private void Thumbnail_DataContextChanged(FrameworkElement sender, DataContextChangedEventArgs e)
    {
        // Recycled templates may change data without a new Loaded event.
        if (sender is not Image image) return;
        thumbnails?.Hide(image);
        DispatcherQueue.TryEnqueue(() => UpdateThumbnailVisibility(image));
    }
    private void Thumbnail_ViewportChanged(FrameworkElement sender, EffectiveViewportChangedEventArgs e)
    {
        if (sender is not Image image) return;
        var viewport = e.EffectiveViewport;
        if (viewport.Width <= 0 || viewport.Height <= 0 || viewport.Right <= 0 || viewport.Bottom <= 0
            || viewport.Left >= image.ActualWidth || viewport.Top >= image.ActualHeight)
            thumbnails?.Hide(image);
        else UpdateThumbnailVisibility(image);
    }
    private void UpdateThumbnailVisibility(Image image)
    {
        if (thumbnails is null) return;
        var (hash, bytes, width, height) = image.DataContext switch
        {
            HistoryRow row when !queueVisible => (row.Item.BlobId, row.Item.Bytes, row.ThumbnailWidth, row.ThumbnailHeight),
            PasteQueueRow row when queueVisible => (row.BlobId, row.Bytes, row.ThumbnailWidth, row.ThumbnailHeight),
            _ => (null, 0L, 0d, 0d)
        };
        if (panelHidden || quitting || settingsPage is not null || !AppWindow.IsVisible || !image.IsLoaded || hash is null)
        { thumbnails.Hide(image); return; }
        var list = queueVisible ? QueueList : HistoryList;
        try
        {
            var bounds = image.TransformToVisual(list).TransformBounds(new Windows.Foundation.Rect(0, 0, image.ActualWidth, image.ActualHeight));
            if (bounds.Width > 0 && bounds.Height > 0 && bounds.Bottom > 0 && bounds.Top < list.ActualHeight
                && bounds.Right > 0 && bounds.Left < list.ActualWidth)
                thumbnails.Show(image, hash, bytes, width, height, Root.XamlRoot.RasterizationScale);
            else thumbnails.Hide(image);
        }
        catch (ArgumentException) { thumbnails.Hide(image); } // Detached during recycling.
    }
    private void RefreshRealizedThumbnails()
    {
        void Visit(DependencyObject element)
        {
            if (element is Image image && image.DataContext is HistoryRow or PasteQueueRow) UpdateThumbnailVisibility(image);
            for (var i = 0; i < VisualTreeHelper.GetChildrenCount(element); i++) Visit(VisualTreeHelper.GetChild(element, i));
        }
        if (!panelHidden && !quitting && settingsPage is null) Visit(queueVisible ? QueueList : HistoryList);
    }
    private void SaveBounds()
    {
        var p = AppWindow.Position; var s = AppWindow.Size;
        try { service.Repository.SetSetting("bounds", $"{p.X},{p.Y},{s.Width},{s.Height}"); }
        catch (Exception ex) { Diagnostics.Log("save-bounds", ex); }
    }
    private void RestoreBounds()
    {
        var values = service.Repository.GetSetting("bounds")?.Split(',');
        if (values?.Length == 4 && values.All(v => int.TryParse(v, out _)))
        {
            var n = values.Select(int.Parse).ToArray();
            AppWindow.MoveAndResize(new RectInt32(n[0], n[1], Math.Clamp(n[2], 440, 900), Math.Clamp(n[3], 480, 1100)));
        }
        else
        {
            var area = DisplayArea.GetFromWindowId(AppWindow.Id, DisplayAreaFallback.Primary).WorkArea;
            AppWindow.Move(new PointInt32(area.X + (area.Width - AppWindow.Size.Width) / 2, area.Y + (area.Height - AppWindow.Size.Height) / 2));
        }
        ClampBounds();
    }
    private void ClampBounds()
    {
        var area = DisplayArea.GetFromWindowId(AppWindow.Id, DisplayAreaFallback.Nearest).WorkArea;
        var s = AppWindow.Size; var p = AppWindow.Position;
        var w = Math.Min(s.Width, area.Width); var h = Math.Min(s.Height, area.Height);
        AppWindow.MoveAndResize(new RectInt32(Math.Clamp(p.X, area.X, area.X + area.Width - w), Math.Clamp(p.Y, area.Y, area.Y + area.Height - h), w, h));
    }
    private async void Search_TextChanged(AutoSuggestBox sender, AutoSuggestBoxTextChangedEventArgs args)
    {
        if (!ready) return;
        var version = ++searchVersion; await Task.Delay(100);
        if (version == searchVersion) await RefreshAsync();
    }
    private async void Filter_Changed(object sender, SelectionChangedEventArgs e) { if (ready) await ApplyFiltersAsync(); }
    private async void HistoryTab_Click(object sender, RoutedEventArgs e) { favorites = false; SetQueueVisible(false); await RefreshAsync(); }
    private async void FavoritesTab_Click(object sender, RoutedEventArgs e) { favorites = true; SetQueueVisible(false); await RefreshAsync(); }
    private async void History_Tapped(object sender, TappedRoutedEventArgs e)
    {
        // The list handles modifier clicks and enters multi-selection after native selection completes.
        if (Native.SelectionModifierDown || dialogOpen) return;
        var current = e.OriginalSource as DependencyObject;
        while (current is not null && !ReferenceEquals(current, sender))
        {
            // A row action must never fall through into paste, regardless of routed-event handling.
            if (current is Microsoft.UI.Xaml.Controls.Primitives.ButtonBase or MenuFlyoutItem) return;
            current = VisualTreeHelper.GetParent(current);
        }
        if ((sender as FrameworkElement)?.Tag is HistorySummary item)
        {
            e.Handled = true;
            if (multiSelecting)
            {
                var row = rows.First(r => r.Item.Id == item.Id);
                (HistoryList.ContainerFromItem(row) as ListViewItem)?.Focus(FocusState.Pointer);
                ToggleHistorySelection(row);
            }
            else await PasteAsync(item);
        }
    }
    private async void Root_KeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (settingsPage is not null)
        {
            if (e.Key == VirtualKey.Escape && !settingsPage.HasModalOperation) { e.Handled = true; CloseSettings(); }
            return;
        }
        if (dialogOpen) return;
        if (queueVisible)
        {
            if (e.Key == VirtualKey.Delete && QueueList.SelectedItem is PasteQueueRow row && !FocusWithinAction())
            { e.Handled = true; await QueueActionAsync(new("queue.remove",[row.Id])); }
            if (e.Key == VirtualKey.Enter && FocusWithin(QueueList) && !FocusWithinAction())
            { e.Handled = true; await PasteQueueNextAsync(); }
            if (e.Key == VirtualKey.Escape) { e.Handled = true; HidePanel(); }
            return;
        }
        if (e.Key == VirtualKey.Delete && FocusWithin(HistoryList) && !FocusWithinAction()) { e.Handled = true; await DeleteAsync(SelectedItems); return; }
        if (e.Key == VirtualKey.Escape) { if (multiSelecting) SetMultiSelecting(false); else HidePanel(); e.Handled = true; }
        if (e.Key is VirtualKey.Down or VirtualKey.Up && SearchBox.FocusState != FocusState.Unfocused)
        {
            var count = HistoryList.Items.Count;
            if (count > 0) { HistoryList.SelectedIndex = Math.Clamp(HistoryList.SelectedIndex + (e.Key == VirtualKey.Down ? 1 : -1), 0, count - 1); HistoryList.ScrollIntoView(HistoryList.SelectedItem); }
            e.Handled = true;
        }
        if (!multiSelecting && e.Key == VirtualKey.Enter && Selected is not null && !FocusWithinAction() && (FocusWithin(SearchBox) || FocusWithin(HistoryList))) { e.Handled = true; await PasteAsync(); }
    }
    private bool FocusWithinAction()
    {
        var current = FocusManager.GetFocusedElement(Root.XamlRoot) as DependencyObject;
        while (current is not null)
        {
            if (current is Microsoft.UI.Xaml.Controls.Primitives.ButtonBase or MenuFlyoutItem) return true;
            current = VisualTreeHelper.GetParent(current);
        }
        return false;
    }
    private bool FocusWithin(DependencyObject ancestor)
    {
        var current = FocusManager.GetFocusedElement(Root.XamlRoot) as DependencyObject;
        while (current is not null) { if (current == ancestor) return true; current = VisualTreeHelper.GetParent(current); }
        return false;
    }
    private async Task PasteAsync(HistorySummary? item = null)
    {
        item ??= Selected;
        if (item is null || pasting || runtime.Pasting || dialogOpen) return;
        pasting = true;
        try
        {
            if(runtime.IsUiProcess)
            {
                Native.AllowSetForegroundWindow((uint)runtime.OtherProcessId);
                HidePanel();
                await runtime.PasteHistoryAsync(item.Id);
                return;
            }
            if (!await WriteAsync(item)) return;
            HidePanel();
            if (!host.RestoreTarget()) { ShowPanel(); ShowStatus("内容已复制；无法恢复目标窗口，请手动 Ctrl+V 粘贴。"); return; }
            await Task.Delay(80);
            if (!runtime.Quitting && !await Native.RequestPasteAsync(host.Target)) { ShowPanel(); ShowStatus("内容已复制；未能请求粘贴，请手动 Ctrl+V。"); }
            else { Notice.IsOpen = false; }
        }
        catch (Exception ex) { Diagnostics.Log("paste", ex); ShowStatus("写入剪贴板失败，请稍后重试。"); }
        finally { pasting = false; }
    }
    private async Task<HistoryItem?> LoadItemAsync(string id)
    {
        var item = await Task.Run(() => service.Repository.GetActive(id));
        if (item is null)
        {
            ShowStatus("该记录已删除或清理，请重新选择。");
            await RefreshAsync();
        }
        return item;
    }
    private async Task<bool> WriteAsync(HistorySummary summary)
    {
        var item = await LoadItemAsync(summary.Id);
        if (item is null) return false;
        if (item.Kind == "files")
        {
            var paths = item.Text!.Split('\n');
            try
            {
                await Task.Run(() =>
                {
                    foreach (var path in paths) File.GetAttributes(path);
                });
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                ShowStatus("原文件或文件夹已移动、删除或无法访问。");
                return false;
            }
            await WriteItemAsync(item);
            return true;
        }
        await WriteItemAsync(item);
        return true;
    }
    private Task WriteItemAsync(HistoryItem item, Func<bool>? allowed = null) => runtime.WriteItemAsync(item, allowed);
    private async void RowCopy_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.Tag is not HistorySummary item) return;
        uiOperations++;
        try { if (await WriteAsync(item)) ShowStatus("已复制到系统剪贴板。"); }
        catch (Exception ex) { Diagnostics.Log("copy", ex); ShowStatus("剪贴板暂时不可写，请重试。"); }
        finally { uiOperations--; }
    }
    private async void RowPreview_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.Tag is not HistorySummary summary || dialogOpen) return;
        dialogOpen = true;
        Image? previewImage = null;
        Microsoft.UI.Xaml.Media.Imaging.SoftwareBitmapSource? previewSource = null;
        ContentDialog? dialog = null;
        try
        {
            var item = await LoadItemAsync(summary.Id);
            if (item is null) return;
            FrameworkElement preview;
            if (item.Kind == "image")
            {
                var width = Math.Clamp(Root.ActualWidth - 96, 280, 640);
                var scale = Root.XamlRoot.RasterizationScale;
                using var decoded = await Task.Run(() => service.Images.LoadPreviewAsync(item,
                    (int)Math.Clamp(Math.Ceiling(width * scale), 1, 4096),
                    (int)Math.Clamp(Math.Ceiling(380 * scale), 1, 4096)));
                previewSource = new Microsoft.UI.Xaml.Media.Imaging.SoftwareBitmapSource();
                await previewSource.SetBitmapAsync(decoded);
                previewImage = new Image { Source = previewSource, MaxWidth = width, MaxHeight = 380, Stretch = Stretch.Uniform };
                preview = previewImage;
            }
            else preview = CreateTextPreview(item.Text ?? item.Detail);
            dialog = new ContentDialog { XamlRoot = Root.XamlRoot, Title = item.Kind == "image" ? item.Detail : "内容预览", Content = new ScrollViewer { Content = preview }, CloseButtonText = "关闭" };
            await ShowDialogAsync(dialog);
        }
        catch (Exception ex) { Diagnostics.Log("preview", ex); ShowStatus("内容预览失败，原记录已保留。"); }
        finally
        {
            if (previewImage is not null) previewImage.Source = null;
            if (dialog is not null) dialog.Content = null;
            // Detaching Image.Source does not close the native bitmap allocation. The
            // source must also be closed if SetBitmapAsync or ShowAsync fails.
            previewSource?.Dispose();
            dialogOpen = false;
        }
    }
    private static TextBox CreateTextPreview(string text) => new()
    {
        // TextBox truncates at the first newline if text is assigned before AcceptsReturn.
        AcceptsReturn = true, IsReadOnly = true, TextWrapping = TextWrapping.Wrap,
        MaxHeight = 380, MinWidth = 280, Text = text
    };

    private static void CheckTextPreview()
    {
        foreach (var newline in new[] { "\n", "\r\n", "\r" })
        {
            var text = $"第一行{newline}{newline}第三行{newline}{new string('长', 500)}{newline}最后一行";
            var preview = CreateTextPreview(text);
            if (preview.Text.ReplaceLineEndings("\n") != text.ReplaceLineEndings("\n"))
                throw new InvalidOperationException($"Multiline preview lost text: expected {text.Length} characters, got {preview.Text.Length}");
        }
    }
    internal void ToggleCapture() => runtime.ToggleCapture();
    private void UpdateCaptureStatus()
    {
        host.UpdateTray();
        _ = RefreshAsync();
    }
    private void ShowStatus(string text) { if (quitting) return; Notice.Message = text; Notice.IsOpen = true; }
    private void ApplyAppearance()
    {
        var settings = service.Settings;
        Root.RequestedTheme = settings.Theme == "Dark" ? ElementTheme.Dark : settings.Theme == "Light" ? ElementTheme.Light : ElementTheme.Default;
        var effects = settings.VisualEffects && !accessibility.HighContrast;
        // WinUI updates the connected backdrop's theme itself. Replacing it from
        // ActualThemeChanged tears down a controller while its theme callback runs.
        if (effects)
        {
            if (SystemBackdrop is not DesktopAcrylicBackdrop) SystemBackdrop = new DesktopAcrylicBackdrop();
        }
        else if (SystemBackdrop is not null) SystemBackdrop = null;
        Root.Background = effects ? null : Application.Current.Resources["ApplicationPageBackgroundThemeBrush"] as Brush;
    }
    internal void Settings_Click(object sender, RoutedEventArgs e)
    {
        if (quitting || dialogOpen || pasting || runtime.Pasting) return;
        if (!AppWindow.IsVisible) ShowPanel();
        OpenSettings();
    }
    private void OpenSettings()
    {
        if (settingsPage is not null) { settingsPage.FocusBack(); return; }
        ++searchVersion;
        thumbnails.Reset(clearCache: false);
        settingsPage = cachedSettingsPage ??= new SettingsPage(service, host.Hwnd, SavePreferencesAsync,
            () => CloseSettings(), () => DispatcherQueue.TryEnqueue(DismissIfInactive), lan, webdav, ocr);
        settingsPage.Enter();
        PageHost.Content = settingsPage;
    }
    private async Task SavePreferencesAsync(AppSettings settings)
    {
        var oldSettings = service.Settings;
        if (!host.ConfigureHotkeys(settings)) throw new HotkeyConflictException();
        try { await service.SaveSettingsAsync(settings); } catch { host.ConfigureHotkeys(oldSettings); throw; }
        if (runtime.Quitting) return;
        ocr.SetEnabled(service.Settings.OcrEnabled);
        ApplyAppearance(); UpdateCaptureStatus();
    }
    private void CloseSettings(bool restoreFocus = true)
    {
        var page = settingsPage;
        if (page is null) return;
        settingsPage = null;
        PageHost.Content = null;
        page.Leave();
        PageHost.Content = HistorySurface;
        if (restoreFocus && !panelHidden && !quitting)
        {
            _ = RefreshAsync();
            FocusCurrentList();
            DispatcherQueue.TryEnqueue(RefreshRealizedThumbnails);
        }
    }
    private void DismissIfInactive()
    {
        if (!quitting && AppWindow.IsVisible && !pickingTransferFolder && settingsPage?.HasModalOperation != true && !host.IsForegroundInApp) HidePanel();
    }
    private async void RowFavorite_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.Tag is not HistorySummary item) return;
        await FavoriteAsync(new[] { item });
    }
    private async Task FavoriteAsync(HistorySummary[] items)
    {
        if (items.Length == 0) return;
        uiOperations++;
        try { await service.ExecuteAsync(new("favorite", items.Select(i => i.Id).ToArray(), !items.All(i => i.Favorite))); }
        catch (Exception ex) { Diagnostics.Log("favorite", ex); ShowStatus("收藏更新失败，请重试。"); }
        finally { uiOperations--; }
    }
    private async void RowDelete_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.Tag is HistorySummary item) await DeleteAsync(new[] { item });
    }
    private async Task DeleteAsync(HistorySummary[] items)
    {
        if (items.Length == 0 || dialogOpen) return; dialogOpen = true;
        try
        {
            var dialog = new ConfirmationDialog
            {
                XamlRoot = Root.XamlRoot, Title = $"删除 {items.Length} 条历史？",
                Content = "所选内容（包括收藏）将删除，并向可信设备传播已同步内容的删除，无法撤销。已加入队列的内容快照会保留，可在队列中单独移除。",
                PrimaryButtonText = "删除", CloseButtonText = "取消", DefaultButton = ContentDialogButton.Close,
                DestructiveButton = ContentDialogButton.Primary
            };
            if (await ShowDialogAsync(dialog, confirmation: true) == ContentDialogResult.Primary) await service.ExecuteAsync(new("delete",items.Select(i => i.Id).ToArray()));
        }
        catch (Exception ex) { Diagnostics.Log("delete", ex); ShowStatus("删除失败，请重试。"); }
        finally { dialogOpen = false; }
    }
    private readonly HashSet<ContentDialog> activeDialogs = [];
    private async Task<ContentDialogResult> ShowDialogAsync(ContentDialog dialog, bool confirmation = false)
    {
        if (runtime.Quitting) return ContentDialogResult.None;
        activeDialogs.Add(dialog);
        try { return confirmation ? await ((ConfirmationDialog)dialog).ShowConfirmationAsync() : await dialog.ShowAsync(); }
        finally { activeDialogs.Remove(dialog); }
    }
    internal void Quit() => runtime.Quit();
    internal void PrepareForExit()
    {
        ocr.SetEnabled(false);
        foreach (var dialog in activeDialogs.ToArray()) dialog.Hide();
        CloseSettings(restoreFocus: false);
    }
    internal async Task DestroyAsync()
    {
        quitting = true;
        ready = false;
        ++searchVersion; ++queueRefreshVersion;
        idleReleaseTimer.Stop();
        idleReleaseTimer.Tick -= IdleRelease_Tick;
        AppWindow.Closing -= Panel_Closing;
        Activated -= Panel_Activated;
        Root.Loaded -= Root_Loaded;
        HistoryList.RemoveHandler(UIElement.TappedEvent, new TappedEventHandler(HistoryList_Tapped));
        runtime.Changed -= RuntimeChanged;
        runtime.TransfersChanged -= UpdateTransfers;
        runtime.StatusChanged -= ShowStatus;
        host.AppearanceChanged -= AppearanceChanged;
        if (Root.XamlRoot is { } root) root.Changed -= XamlRoot_Changed;
        CloseSettings(restoreFocus: false);
        DisposeSettingsCache();
        thumbnails.Reset(clearCache: true);
        rows.Clear(); queueRows.Clear();
        HistoryList.ItemsSource = null; QueueList.ItemsSource = null;
        SaveBounds();
        await ocr.DisposeAsync();
        await thumbnails.Completion;
        SystemBackdrop = null;
        // WinUI retains native caption rendering resources across Close unless reset.
        // https://github.com/microsoft/microsoft-ui-xaml/issues/12210
        AppWindow.TitleBar.ResetToDefault();
        host.DetachPanel();
        Content = null;
        Close();
    }
    internal async Task SmokeCheckAsync()
    {
        if (!host.ClipboardListening) throw new InvalidOperationException("Clipboard listener not registered");
        await service.SaveSettingsAsync(service.Settings with { Paused = true, VisualEffects = false, Theme = "Dark" });
        ApplyAppearance(); await RefreshAsync();
        CheckSettingsLifecycle();
        await SettingsPage.CheckReuseAsync(service, host.Hwnd);
        await CheckQueueLifecycleAsync();
        await CheckMultiSelectionAsync();
        CheckTextPreview();
        await CheckHistoryRemovalAsync();
        await CheckFiltersAsync();
        await CheckThumbnailPresenterAsync();
        AppWindow.Show(activateWindow: false);
        try
        {
            await CheckAppearanceAsync();
            await CheckQueueAndConfirmationLayoutAsync();
        }
        finally { AppWindow.Hide(); }
    }
    private async Task CheckAppearanceAsync()
    {
        var original = service.Settings;
        try
        {
            await Task.Delay(100);
            foreach (var effects in new[] { true, false })
            foreach (var theme in new[] { "Light", "Dark", "System", "Dark" })
            {
                OpenSettings();
                await settingsPage!.UsageRefresh;
                await settingsPage.SaveAppearanceForCheckAsync(theme, effects);
                await Task.Delay(50); // Flush theme/layout/backdrop callbacks on the connected window.
                var expectedTheme = theme == "Light" ? ElementTheme.Light : theme == "Dark" ? ElementTheme.Dark : ElementTheme.Default;
                if (Root.RequestedTheme != expectedTheme || service.Settings.Theme != theme
                    || (SystemBackdrop is not null) != (effects && !accessibility.HighContrast)
                    || !ReferenceEquals(PageHost.Content, HistorySurface))
                    throw new InvalidOperationException("Saved appearance did not apply immediately");
                var backdrop = SystemBackdrop;
                ApplyAppearance();
                if (!ReferenceEquals(backdrop, SystemBackdrop))
                    throw new InvalidOperationException("Appearance refresh recreated the connected backdrop");
            }
        }
        finally { await SavePreferencesAsync(original); }
    }
    private async Task CheckHistoryRemovalAsync()
    {
        await service.MutateAsync(r =>
        {
            r.Delete();
            for (var i = 0; i < 120; i++) r.UpsertText($"History motion {i}", null);
        });
        await RefreshAsync();
        await RefreshAsync(append: true);
        var original = rows.ToDictionary(row => row.Item.Id);
        var selected = rows[60];
        HistoryList.SelectedItems.Clear(); HistoryList.SelectedItem = selected;
        var deleted = new[] { rows[0].Item.Id, rows[30].Item.Id, rows[119].Item.Id };
        var reset = false;
        var replaced = false;
        void Changed(object? sender, System.Collections.Specialized.NotifyCollectionChangedEventArgs e)
        {
            reset |= e.Action == System.Collections.Specialized.NotifyCollectionChangedAction.Reset;
            replaced |= e.Action == System.Collections.Specialized.NotifyCollectionChangedAction.Replace;
        }
        rows.CollectionChanged += Changed;
        try
        {
            foreach (var favorite in new[] { true, false })
            {
                await service.MutateAsync(r => r.SetFavorite(new[] { selected.Item.Id }, favorite));
                await RefreshAsync(preserveRows: true);
                if (reset || replaced || !ReferenceEquals(rows[60], selected) || selected.Item.Favorite != favorite
                    || selected.FavoriteActionText != (favorite ? "取消收藏" : "收藏")
                    || !HistoryList.SelectedItems.Contains(selected))
                    throw new InvalidOperationException("Favorite update replaced the row or lost its state/selection");
            }
            await service.MutateAsync(r => r.Delete(deleted));
            await RefreshAsync(preserveRows: true);
            if (reset || rows.Count != 117 || nextOffset != 117
                || rows.Any(row => deleted.Contains(row.Item.Id) || !ReferenceEquals(row, original[row.Item.Id]))
                || !HistoryList.SelectedItems.Contains(selected))
                throw new InvalidOperationException("History deletion recreated surviving rows or lost loaded history/selection");
            await service.MutateAsync(r => r.Delete());
            await RefreshAsync(preserveRows: true);
            if (reset || rows.Count != 0 || EmptyState.Visibility != Visibility.Visible)
                throw new InvalidOperationException("History deletion empty state failed");
        }
        finally { rows.CollectionChanged -= Changed; }
    }
    private void CheckSettingsLifecycle()
    {
        if (settingsPage is not null || cachedSettingsPage is not null || PageHost.Content is SettingsPage)
            throw new InvalidOperationException("Settings allocated before navigation");
        OpenSettings();
        var first = settingsPage ?? throw new InvalidOperationException("Settings not created on entry");
        if (!ReferenceEquals(PageHost.Content, first)) throw new InvalidOperationException("Settings not attached");
        CloseSettings(restoreFocus: false);
        if (first.IsDisposed || first.IsActive || first.Content is null || settingsPage is not null || !ReferenceEquals(PageHost.Content, HistorySurface))
            throw new InvalidOperationException("Settings did not become inactive after leaving");
        ((TextBox)first.FindName("ExclusionsBox")).Text = "unsaved edit";
        OpenSettings();
        if (!ReferenceEquals(first, settingsPage) || !first.IsActive
            || ((TextBox)first.FindName("ExclusionsBox")).Text.ReplaceLineEndings("\n") != service.Settings.Exclusions.ReplaceLineEndings("\n"))
            throw new InvalidOperationException("Settings were recreated or retained unsaved edits");
        CloseSettings(restoreFocus: false);
    }
    private void DisposeSettingsCache()
    {
        cachedSettingsPage?.Dispose();
        cachedSettingsPage = null;
    }
    private async Task CheckThumbnailPresenterAsync()
    {
        // Synthetic images in the smoke-test directory only; never access the real clipboard.
        using var bitmap = new Windows.Graphics.Imaging.SoftwareBitmap(Windows.Graphics.Imaging.BitmapPixelFormat.Bgra8,
            16, 8, Windows.Graphics.Imaging.BitmapAlphaMode.Premultiplied);
        var imported = await service.Images.ImportAsync(await ImageStore.EncodeAsync(bitmap, Windows.Graphics.Imaging.BitmapEncoder.PngEncoderId), "PNG");
        var row = new HistoryRow(new HistorySummary("smoke", "image", "", 0, imported.Hash, imported.Mime,
            imported.Width, imported.Height, imported.Bytes, 0, false));
        var first = new Image(); var second = new Image();
        var gate = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var loads = 0;
        var probe = new ThumbnailPresenter(_ => { loads++; return gate.Task; });
        void ShowSample(Image image) => probe.Show(image, imported.Hash, imported.Bytes, row.ThumbnailWidth, row.ThumbnailHeight, 1);
        ShowSample(first); ShowSample(second);
        probe.Hide(first); // Recycling while a decode is pending must not restore the old image.
        gate.SetResult(service.Images.ThumbnailPath(imported.Hash));
        await probe.Completion.WaitAsync(TimeSpan.FromSeconds(10));
        if (loads != 1 || first.Source is not null || second.Source is null)
            throw new InvalidOperationException("Thumbnail coalescing or recycled target check failed");
        ShowSample(first);
        if (!ReferenceEquals(first.Source, second.Source)) throw new InvalidOperationException("Thumbnail cache reuse failed");
        probe.Reset(clearCache: true);
        if (first.Source is not null || second.Source is not null) throw new InvalidOperationException("Thumbnail release failed");

        gate = new(TaskCreationOptions.RunContinuationsAsynchronously);
        ShowSample(first);
        probe.Reset(clearCache: true);
        gate.SetResult(service.Images.ThumbnailPath(imported.Hash));
        await probe.Completion.WaitAsync(TimeSpan.FromSeconds(10));
        if (first.Source is not null) throw new InvalidOperationException("Stale thumbnail restored after idle clear");
        var wideRow = new HistoryRow(new HistorySummary("wide", "image", "", 0, imported.Hash, imported.Mime, 256, 65, 50 * 1024, 0, false));
        if (Math.Abs((wideRow.ThumbnailWidth / wideRow.ThumbnailHeight) - (256.0 / 65.0)) > 0.01)
            throw new InvalidOperationException("Wide image row aspect ratio check failed");

        var displayProbe = new ThumbnailPresenter(service.EnsureDisplayImageAsync);
        var target = new Image();
        foreach (var (width, height, largeFile) in new[]
        {
            (1024, 256, false), (256, 1024, false), (1024, 1024, false),
            (2048, 512, false), (1024, 256, true), (256, 1024, true)
        })
        {
            using var sample = new Windows.Graphics.Imaging.SoftwareBitmap(Windows.Graphics.Imaging.BitmapPixelFormat.Bgra8,
                width, height, Windows.Graphics.Imaging.BitmapAlphaMode.Premultiplied);
            if (largeFile)
            {
                var pixels = new byte[width * height * 4];
                new Random(42).NextBytes(pixels);
                for (var i = 3; i < pixels.Length; i += 4) pixels[i] = 255;
                sample.CopyFromBuffer(System.Runtime.InteropServices.WindowsRuntime.WindowsRuntimeBufferExtensions.AsBuffer(pixels));
            }
            var asset = await service.Images.ImportAsync(await ImageStore.EncodeAsync(sample, Windows.Graphics.Imaging.BitmapEncoder.PngEncoderId), "PNG");
            if (ImageStore.ShouldUseThumbnail(asset.Bytes) != largeFile)
                throw new InvalidOperationException("Decode fixture did not exercise the requested image tier");
            var sampleRow = new HistoryRow(new HistorySummary("decode", "image", "", 0, asset.Hash, asset.Mime,
                asset.Width, asset.Height, asset.Bytes, 0, false));
            foreach (var scale in new[] { 1d, 2d, 4d })
            {
                displayProbe.Reset(clearCache: true);
                displayProbe.Show(target, asset.Hash, asset.Bytes, sampleRow.ThumbnailWidth, sampleRow.ThumbnailHeight, scale);
                await displayProbe.Completion.WaitAsync(TimeSpan.FromSeconds(10));
                if (target.Source is not Microsoft.UI.Xaml.Media.Imaging.BitmapImage decoded)
                    throw new InvalidOperationException("Display image decode failed");
                var limit = largeFile ? 256 : 512;
                var expectedEdge = Math.Min(limit, Math.Ceiling(Math.Max(sampleRow.ThumbnailWidth, sampleRow.ThumbnailHeight) * scale));
                if (Math.Abs(Math.Max(decoded.DecodePixelWidth, decoded.DecodePixelHeight) - expectedEdge) > 1
                    || Math.Min(decoded.DecodePixelWidth, decoded.DecodePixelHeight) != 0
                    || Math.Abs(decoded.PixelWidth * (double)height / width - decoded.PixelHeight) > 1)
                    throw new InvalidOperationException($"Decode bounds/aspect ratio failed: {width}x{height}, scale {scale}, large {largeFile}: {decoded.PixelWidth}x{decoded.PixelHeight}");
                var expectedWidth = width >= height ? (int)expectedEdge : (int)Math.Ceiling(expectedEdge * width / height);
                var expectedHeight = width >= height ? (int)Math.Ceiling(expectedEdge * height / width) : (int)expectedEdge;
                if (displayProbe.CachedBytes != (long)expectedWidth * expectedHeight * 4)
                    throw new InvalidOperationException("Decoded image cache cost does not match its pixels");
                displayProbe.Hide(target);
            }
        }

        displayProbe.Reset(clearCache: true);
        for (var i = 0; i < 8; i++)
        {
            using var sample = new Windows.Graphics.Imaging.SoftwareBitmap(Windows.Graphics.Imaging.BitmapPixelFormat.Bgra8,
                1024, 1024 - i, Windows.Graphics.Imaging.BitmapAlphaMode.Premultiplied);
            var asset = await service.Images.ImportAsync(await ImageStore.EncodeAsync(sample, Windows.Graphics.Imaging.BitmapEncoder.PngEncoderId), "PNG");
            var sampleRow = new HistoryRow(new HistorySummary("budget", "image", "", 0, asset.Hash, asset.Mime,
                asset.Width, asset.Height, asset.Bytes, 0, false));
            displayProbe.Show(target, asset.Hash, asset.Bytes, sampleRow.ThumbnailWidth, sampleRow.ThumbnailHeight, 4);
            await displayProbe.Completion.WaitAsync(TimeSpan.FromSeconds(10));
            if (target.Source is null) throw new InvalidOperationException("Cache budget fixture decode failed");
            displayProbe.Hide(target);
        }
        if (displayProbe.CachedCount >= 8 || displayProbe.CachedBytes > 6 * 1024 * 1024)
            throw new InvalidOperationException("Decoded image cache did not evict at its byte budget");
        displayProbe.Reset(clearCache: true);
    }
}
