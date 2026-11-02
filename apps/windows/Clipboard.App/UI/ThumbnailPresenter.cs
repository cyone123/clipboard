using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media.Imaging;

namespace Clip;

// All state and XAML objects belong to the UI thread. A single pump coalesces identical
// requests and skips offscreen work rather than queuing a task per realized list item.
internal sealed class ThumbnailPresenter(Func<string, Task<string>> ensureThumbnail)
{
    private readonly record struct Key(string Hash, int Width, int Height);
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

    internal void Show(Image image, HistoryRow row, double scale)
    {
        if (row.Item.BlobId is not { } hash) { Hide(image); return; }
        var key = new Key(hash, (int)Math.Clamp(Math.Ceiling(row.ThumbnailWidth * scale), 1, 256),
            (int)Math.Clamp(Math.Ceiling(row.ThumbnailHeight * scale), 1, 256));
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
                        var path = await ensureThumbnail(key.Hash);
                        if (version != generation || !visible.Values.Any(r => r.Key == key)) continue;
                        source = new BitmapImage { DecodePixelWidth = key.Width, DecodePixelHeight = key.Height };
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
