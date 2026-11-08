using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media.Imaging;

namespace Clip;

// All state and XAML objects belong to the UI thread. A single pump coalesces identical
// requests and skips offscreen work rather than queuing a task per realized list item.
internal sealed class ThumbnailPresenter
{
    private readonly Func<string, long, Task<string>> ensureSource;
    private readonly record struct Key(string Hash, long Bytes, int Width, int Height);
    private sealed class Request(Key key)
    {
        internal readonly Key Key = key;
        internal bool Completed;
    }
    private readonly Dictionary<Image, Request> visible = new();
    // Each disk thumbnail is at most 256 x 256 BGRA, charged conservatively in full.
    // Visible Image.Source references are released separately when leaving the viewport.
    private readonly BoundedLruCache<Key, BitmapImage> cache = new(24, 6 * 1024 * 1024);
    private bool pumping;
    private int generation;
    internal Task Completion { get; private set; } = Task.CompletedTask;

    internal ThumbnailPresenter(Func<string, long, Task<string>> ensureSource)
    {
        this.ensureSource = ensureSource;
    }

    internal ThumbnailPresenter(Func<string, Task<string>> ensureThumbnail)
        : this((hash, _) => ensureThumbnail(hash))
    {
    }

    internal void Show(Image image, HistoryRow row, double scale)
    {
        if (row.Item.BlobId is not { } hash) { Hide(image); return; }
        var isThumbnail = ImageStore.ShouldUseThumbnail(row.Item.Bytes);
        int targetWidth;
        int targetHeight;
        if (isThumbnail)
        {
            var physW = Math.Max(1, (int)Math.Ceiling(row.ThumbnailWidth * scale));
            var physH = Math.Max(1, (int)Math.Ceiling(row.ThumbnailHeight * scale));
            var fit = Math.Min(1d, Math.Min(256d / physW, 256d / physH));
            targetWidth = Math.Max(1, (int)Math.Round(physW * fit));
            targetHeight = Math.Max(1, (int)Math.Round(physH * fit));
        }
        else
        {
            if (row.Item.Width > 1024 || row.Item.Height > 1024)
            {
                var physW = Math.Max(1, (int)Math.Ceiling(row.ThumbnailWidth * scale));
                var physH = Math.Max(1, (int)Math.Ceiling(row.ThumbnailHeight * scale));
                var fit = Math.Min(1d, Math.Min(512d / physW, 512d / physH));
                targetWidth = Math.Max(1, (int)Math.Round(physW * fit));
                targetHeight = Math.Max(1, (int)Math.Round(physH * fit));
            }
            else
            {
                targetWidth = 0;
                targetHeight = 0;
            }
        }
        var key = new Key(hash, row.Item.Bytes, targetWidth, targetHeight);
        if (visible.TryGetValue(image, out var previous) && previous.Key == key) return;
        Hide(image);
        var request = new Request(key);
        visible.Add(image, request);
        if (cache.TryGet(key, out var source)) { image.Source = source; request.Completed = true; }
        if (!pumping) Completion = PumpAsync();
    }
    internal void Hide(Image image) { visible.Remove(image); image.Source = null; }
    internal void Reset(bool clearCache)
    {
        generation++;
        foreach (var image in visible.Keys) image.Source = null;
        visible.Clear();
        if (clearCache) cache.Clear();
    }
    private async Task PumpAsync()
    {
        pumping = true;
        try
        {
            while (true)
            {
                var next = visible.FirstOrDefault(pair => !pair.Value.Completed);
                if (next.Key is null) return;
                var key = next.Value.Key;
                var version = generation;
                try
                {
                    if (!cache.TryGet(key, out var source))
                    {
                        var path = await ensureSource(key.Hash, key.Bytes);
                        if (version != generation || !visible.Values.Any(r => r.Key == key)) continue;
                        source = new BitmapImage();
                        if (key.Width > 0 && key.Height > 0)
                        {
                            if (key.Width >= key.Height) source.DecodePixelWidth = key.Width;
                            else source.DecodePixelHeight = key.Height;
                        }
                        using var file = File.OpenRead(path);
                        using var stream = file.AsRandomAccessStream();
                        await source.SetSourceAsync(stream);
                        if (version != generation || !visible.Values.Any(r => r.Key == key)) continue;
                        cache.Add(key, source, 256 * 256 * 4);
                    }
                    foreach (var (image, request) in visible.Where(pair => pair.Value.Key == key).ToArray())
                    {
                        request.Completed = true;
                        image.Source = source;
                    }
                }
                catch (Exception ex)
                {
                    Diagnostics.Log("thumbnail", ex);
                    // A missing/deleted/corrupt thumbnail must not block other visible rows.
                    if (version == generation)
                        foreach (var request in visible.Values.Where(r => r.Key == key)) request.Completed = true;
                }
            }
        }
        finally { pumping = false; }
    }
}
