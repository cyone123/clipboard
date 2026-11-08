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
    // Charge the requested decode bounds in BGRA for originals and disk thumbnails.
    // Visible Image.Source references are released separately when leaving the viewport.
    private readonly BoundedLruCache<Key, BitmapImage> cache = new(24, 6 * 1024 * 1024);
    private bool pumping;
    private int generation;
    internal Task Completion { get; private set; } = Task.CompletedTask;
    internal long CachedBytes => cache.Bytes;
    internal int CachedCount => cache.Count;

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
        var limit = ImageStore.ShouldUseThumbnail(row.Item.Bytes) ? 256 : 512;
        var physW = Math.Max(1, (int)Math.Ceiling(row.ThumbnailWidth * scale));
        var physH = Math.Max(1, (int)Math.Ceiling(row.ThumbnailHeight * scale));
        var fit = Math.Min(1d, Math.Min((double)limit / physW, (double)limit / physH));
        var targetWidth = Math.Max(1, (int)Math.Round(physW * fit));
        var targetHeight = Math.Max(1, (int)Math.Round(physH * fit));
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
                        if (key.Width >= key.Height) source.DecodePixelWidth = key.Width;
                        else source.DecodePixelHeight = key.Height;
                        using var file = File.OpenRead(path);
                        using var stream = file.AsRandomAccessStream();
                        await source.SetSourceAsync(stream);
                        if (version != generation || !visible.Values.Any(r => r.Key == key)) continue;
                        // PixelWidth/Height report the intrinsic size, even after a scaled decode.
                        // Derive the other edge from that aspect ratio and round up for budgeting.
                        var decodedWidth = key.Width >= key.Height ? key.Width
                            : (int)Math.Ceiling((double)key.Height * source.PixelWidth / source.PixelHeight);
                        var decodedHeight = key.Width >= key.Height
                            ? (int)Math.Ceiling((double)key.Width * source.PixelHeight / source.PixelWidth) : key.Height;
                        cache.Add(key, source, (long)decodedWidth * decodedHeight * 4);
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
