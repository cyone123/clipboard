using Clip;

if(args.Length==2 && args[0]=="--batch-crash-child") { await BatchCrashChecks.Child(args[1]);return; }
if(args.Length==2 && args[0]=="--batch-datasets") { BatchValidation.Create(args[1]);return; }
if(args.Length==3 && args[0]=="--batch-validation") { await BatchValidation.Windows(args[1],args[2]);return; }
if(args.Length==3 && args[0]=="--batch-validation-server") { await BatchValidation.Server(args[1],args[2]);return; }


LanHistoryChecks.Run((value, message) => { if (!value) throw new Exception(message); Console.WriteLine("PASS " + message); });
await WebDavChecks.Run((value,message)=>{if(!value)throw new Exception(message);Console.WriteLine("PASS "+message);});
HistoryFilterChecks.Run((value, message) => { if (!value) throw new Exception(message); Console.WriteLine("PASS " + message); });
ImageOcrHistoryChecks.Run((value, message) => { if (!value) throw new Exception(message); Console.WriteLine("PASS " + message); });

if (args.Contains("--native-clipboard-test"))
{
    NativeClipboardChecks.Run();
    return;
}

var directory = Path.Combine(Path.GetTempPath(), "ClipSelfTest", Guid.NewGuid().ToString("N"));
var repository = new HistoryRepository(directory);
void Check(bool condition, string message) { if (!condition) throw new Exception(message); Console.WriteLine("PASS " + message); }
await HistoryFilterChecks.CheckRetentionAsync(Check);
await WindowsFileTransferChecks.Run(Check);
await WindowsBatchChecks.Run(Check);
await BatchCrashChecks.Run(Check);
var a = repository.UpsertText("A", "test");
repository.UpsertText("B", "test");
var repeated = repository.UpsertText("A", "test");
Check(repository.Search().Count == 2 && a.Id == repeated.Id && repeated.FirstAt == a.FirstAt && repeated.LastAt >= a.LastAt,
    "repeat capture retains identity and first timestamp while refreshing the recent timestamp");
repository.UpsertText("a", null); repository.UpsertText("A\n", null); repository.UpsertText("A\r\n", null);
Check(repository.Search().Count == 5, "case and line endings retain identity");
var reopened = new HistoryRepository(directory);
Check(reopened.Search().Count == 5, "committed history survives reopen");
Check(reopened.Search("B").Single().Text == "B", "search filters text");
Console.WriteLine("Temporary test data: " + directory);
var images = new ImageStore(directory);
var pixels = new byte[] { 0, 0, 255, 128, 255, 0, 0, 255 };
using var bitmap = Windows.Graphics.Imaging.SoftwareBitmap.CreateCopyFromBuffer(System.Runtime.InteropServices.WindowsRuntime.WindowsRuntimeBufferExtensions.AsBuffer(pixels), Windows.Graphics.Imaging.BitmapPixelFormat.Bgra8, 2, 1, Windows.Graphics.Imaging.BitmapAlphaMode.Straight);
var dib = DibCodec.Encode(bitmap);
using var decoded = DibCodec.Decode(dib);
var roundtrip = new byte[8]; decoded.CopyToBuffer(System.Runtime.InteropServices.WindowsRuntime.WindowsRuntimeBufferExtensions.AsBuffer(roundtrip));
Check(pixels.SequenceEqual(roundtrip), "DIBV5 preserves BGRA pixels and alpha");
var imported = await images.ImportAsync(dib, "DIB");
Check(imported.Representation == "normalized" && imported.Width == 2 && imported.Height == 1 && File.Exists(images.ThumbnailPath(imported.Hash)), "DIB imports as PNG with separate thumbnail");
var original = await File.ReadAllBytesAsync(images.OriginalPath(imported.Hash));
var again = await images.ImportAsync(original, "PNG");
Check(again.Hash == imported.Hash && original.SequenceEqual(await File.ReadAllBytesAsync(images.OriginalPath(again.Hash))), "PNG original bytes retained on repeat import");
bool rejected = false; try { ImageStore.ValidateDimensions(100000, 100000); } catch (InvalidDataException) { rejected = true; }
Check(rejected, "pixel limit rejects oversized dimensions");
rejected = false; try { await images.ImportAsync(new byte[] { 0, 1, 2 }, "PNG"); } catch { rejected = true; }
Check(rejected, "invalid encoded image rejected");
var previewItem = repository.Upsert("image:" + imported.Hash, "image", null, imported.Hash, imported.Mime,
    imported.Width, imported.Height, imported.Bytes, imported.Format, imported.Representation, null);
using (var preview = await images.LoadPreviewAsync(previewItem, 1, 1))
    Check(preview.PixelWidth == 1 && preview.PixelHeight == 1
        && preview.BitmapAlphaMode == Windows.Graphics.Imaging.BitmapAlphaMode.Premultiplied,
        "preview decodes to display bounds with renderable alpha");
using (var preview = await images.LoadPreviewAsync(previewItem, 100, 100))
{
    var previewPixels = new byte[8]; preview.CopyToBuffer(System.Runtime.InteropServices.WindowsRuntime.WindowsRuntimeBufferExtensions.AsBuffer(previewPixels));
    Check(preview.PixelWidth == 2 && preview.PixelHeight == 1 && previewPixels[3] == 128 && previewPixels[7] == 255,
        "preview does not upscale and retains alpha");
}
Check(!Directory.EnumerateFiles(Path.Combine(directory, "compatible")).Any()
    && original.SequenceEqual(await File.ReadAllBytesAsync(images.OriginalPath(imported.Hash))),
    "preview leaves originals intact and creates no clipboard compatibility files");
repository.Delete(new[] { previewItem.Id });
repository.SetFavorite(new[] { a.Id }, true);
repository.EnforceLimits(1, 1024);
Check(repository.Search().Any(i => i.Id == a.Id && i.Favorite) && repository.Search().Count(i => !i.Favorite) == 1, "capacity eviction preserves favorites");
var revived = repository.UpsertText("B", null);
Check(revived.Text == "B", "evicted text can be recaptured with its body");
repository.Delete(new[] { a.Id });
var newA = repository.UpsertText("A", null);
Check(newA.Id != a.Id, "explicit delete starts a new lifecycle on recapture");
var preferences = new AppSettings();
Check(preferences.Excludes("keepassxc", null) && !preferences.Excludes("notepad", null), "process exclusions ignore extension and case");
Check((preferences with { Exclusions = @"C:\Private\vault.exe" }).Excludes("vault", @"c:\private\VAULT.EXE"), "path exclusion matches full path ignoring case");
Check(preferences.Excludes(null, null), "unknown source fails closed with privacy rules");
repository.SetSetting("preferences", preferences.Serialize());
Check(AppSettings.Load(repository.GetSetting("preferences")).HistoryLimit == 5000, "preferences persist");
repository.Delete();
Check(repository.Search().Count == 0 && repository.LiveBlobHashes().Count == 0, "clear removes all live history and references");
for (var i = 0; i < 205; i++) repository.UpsertText($"分页样本 {i}", null);
var first = repository.Search(limit: 100);
var second = repository.Search(limit: 100, offset: 100);
var third = repository.Search(limit: 100, offset: 200);
Check(first.Count == 100 && second.Count == 100 && third.Count == 5 && !first.Select(i => i.Id).Intersect(second.Select(i => i.Id)).Any(), "history pagination reaches older records without overlap");
var longBody = new string('长', 10000) + "only-at-the-end";
var longItem = repository.UpsertText(longBody, null);
var summary = repository.SearchSummaries("only-at-the-end").Single();
Check(summary.Id == longItem.Id && summary.Summary.Length == 200 && summary.TextLength == longBody.Length,
    "summary projection is bounded while search matches the complete body");
Check(repository.GetActive(summary.Id)?.Text == longBody, "on-demand body retains complete clipboard text");
repository.SetFavorite(new[] { summary.Id }, true);
Check(repository.SearchSummaries("only-at-the-end", "text", true).Single().Favorite
    && repository.SearchSummaries("only-at-the-end", "image").Count == 0, "summary filters preserve favorites and kind");
var summaryFirst = repository.SearchSummaries(limit: 100);
var summarySecond = repository.SearchSummaries(limit: 100, offset: 100);
Check(summaryFirst.Count == 100 && summarySecond.Count == 100
    && !summaryFirst.Select(i => i.Id).Intersect(summarySecond.Select(i => i.Id)).Any(), "summary pagination has no overlap");
repository.Delete(new[] { summary.Id });
Check(repository.GetActive(summary.Id) is null, "deleted summary cannot retrieve a stale body");
var evictedItem = repository.UpsertText("evict-on-demand", null);
repository.EnforceLimits(0, 0);
Check(repository.GetActive(evictedItem.Id) is null, "evicted summary cannot retrieve a stale body");
images.CollectOrphans(new HashSet<string>());
Check(!File.Exists(images.OriginalPath(imported.Hash)) && !File.Exists(images.ThumbnailPath(imported.Hash)), "orphan collection reclaims originals and derived caches");
await CaptureQueueChecks.RunAsync(Check);
await PasteQueueChecks.RunAsync(Check);
await AutomaticQueueChecks.RunAsync(Check);
PasteInputChecks.Run(Check);
var thumbnailCache = new BoundedLruCache<string, object>(2, 10);
var cachedA = new object(); var cachedB = new object();
thumbnailCache.Add("a", cachedA, 4); thumbnailCache.Add("b", cachedB, 4);
Check(thumbnailCache.TryGet("a", out var cached) && ReferenceEquals(cached, cachedA), "thumbnail cache reuses a decoded source");
thumbnailCache.Add("c", new object(), 4);
Check(!thumbnailCache.TryGet("b", out _) && thumbnailCache.TryGet("a", out _) && thumbnailCache.Count == 2,
    "thumbnail cache evicts the least recently used entry at its count limit");
thumbnailCache.Add("d", new object(), 8);
Check(thumbnailCache.Count == 1 && thumbnailCache.Bytes == 8 && !thumbnailCache.TryGet("a", out _),
    "thumbnail cache evicts enough entries to respect its byte budget");
thumbnailCache.Add("d", new object(), 3);
Check(thumbnailCache.Count == 1 && thumbnailCache.Bytes == 3, "thumbnail replacement updates the charged size");
thumbnailCache.Add("oversized", new object(), 11);
Check(thumbnailCache.Count == 1 && thumbnailCache.Bytes == 3 && !thumbnailCache.TryGet("oversized", out _),
    "oversized thumbnail is not retained in the cache");
thumbnailCache.Clear();
Check(thumbnailCache.Count == 0 && thumbnailCache.Bytes == 0 && !thumbnailCache.TryGet("d", out _),
    "idle thumbnail cache clear releases entries and resets its budget");
File.Delete(images.ThumbnailPath(imported.Hash));
// Reimport after the earlier orphan cleanup, then exercise the streamed rebuild path.
await images.ImportAsync(original, "PNG");
File.Delete(images.ThumbnailPath(imported.Hash));
await images.EnsureThumbnailAsync(imported.Hash);
Check(File.Exists(images.ThumbnailPath(imported.Hash)), "missing thumbnail can be rebuilt on demand from the original stream");
Check(!ImageStore.ShouldUseThumbnail(100 * 1024), "images up to 100KB do not use thumbnails");
Check(!ImageStore.ShouldUseThumbnail(1024), "small image does not use thumbnails");
Check(ImageStore.ShouldUseThumbnail(100 * 1024 + 1), "images larger than 100KB use thumbnails");
Check(ImageStore.ShouldUseThumbnail(500 * 1024), "500KB image uses thumbnails");
var clipboardItem = repository.Upsert("image:" + imported.Hash, "image", null, imported.Hash, imported.Mime,
    imported.Width, imported.Height, imported.Bytes, imported.Format, imported.Representation, null);
var testService = new HistoryService(new ClipboardAccess(0, () => (null, null)), repository, images, disableCapture: true);
Check(await testService.EnsureDisplayImageAsync(imported.Hash, 100 * 1024) == images.OriginalPath(imported.Hash),
    "tiered display image returns original path for images <= 100KB");
Check(await testService.EnsureDisplayImageAsync(imported.Hash, 100 * 1024 + 1) == images.ThumbnailPath(imported.Hash),
    "tiered display image returns thumbnail path for images > 100KB");
var imageOnly = await testService.PrepareClipboardImageAsync(clipboardItem);
Check(imageOnly.FilePath is null && imageOnly.Png.SequenceEqual(original) && imageOnly.Dib.Length > 0,
    "default image copy produces bitmap formats without a file");
await testService.SaveSettingsAsync(testService.Settings with { PasteImagesAsFiles = true });
var imageWithFile = await testService.PrepareClipboardImageAsync(clipboardItem);
Check(imageWithFile.FilePath is { } path && Path.GetExtension(path) == ".png"
    && Path.GetFileName(path).StartsWith("clip-", StringComparison.Ordinal)
    && DateTime.TryParseExact(Path.GetFileNameWithoutExtension(path)[5..], "yyyy-MM-dd_HH-mm-ss",
        System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.None, out _)
    && (await File.ReadAllBytesAsync(path)).SequenceEqual(original)
    && imageOnly.Png.SequenceEqual(imageWithFile.Png) && imageOnly.Dib.SequenceEqual(imageWithFile.Dib),
    "file paste stages the original image under a timestamped name while preserving the bitmap representations");
var repeatedImage = await testService.PrepareClipboardImageAsync(clipboardItem);
Check(repeatedImage.FilePath != imageWithFile.FilePath && File.Exists(imageWithFile.FilePath),
    "copying the same image again stages a separate file without replacing the previous one");
await testService.SaveSettingsAsync(testService.Settings with { PasteImagesAsFiles = false });
Check((await testService.PrepareClipboardImageAsync(clipboardItem)).FilePath is null,
    "disabling file paste stops publishing image paths");
await testService.DrainAsync();
