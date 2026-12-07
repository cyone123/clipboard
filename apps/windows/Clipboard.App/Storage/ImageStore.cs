using System.Globalization;
using System.Runtime.InteropServices.WindowsRuntime;
using Windows.Graphics.Imaging;
using Windows.Storage.Streams;

namespace Clip;

internal interface IBlobStore { string OriginalPath(string hash); }
internal sealed record ImportedImage(string Hash, string Mime, int Width, int Height, long Bytes, string Format, string Representation);

internal sealed class ImageStore : IBlobStore
{
    internal const int MaxPixels = 40_000_000;
    internal const int MaxBytes = 25 * 1024 * 1024;
    internal const long ThumbnailThresholdBytes = 100 * 1024;
    internal static bool ShouldUseThumbnail(long bytes) => bytes > ThumbnailThresholdBytes;
    private readonly string root;
    internal ImageStore(string? root = null)
    {
        this.root = root ?? HistoryRepository.DataDirectory;
        foreach (var folder in new[] { "blobs", "thumbs", "compatible", "tmp" }) Directory.CreateDirectory(Path.Combine(this.root, folder));
    }
    public string OriginalPath(string hash) => SafePath("blobs", hash);
    internal string ThumbnailPath(string hash) => SafePath("thumbs", hash + ".png");
    internal long OriginalBytes => Directory.EnumerateFiles(Path.Combine(root, "blobs")).Sum(path => new FileInfo(path).Length);
    private string SafePath(string folder, string name)
    {
        if (name.Replace(".png", "").Length != 64 || name.Replace(".png", "").Any(c => !Uri.IsHexDigit(c))) throw new InvalidDataException();
        return Path.Combine(root, folder, name);
    }
    internal async Task<ImportedImage> ImportAsync(byte[] input, string format, int maxBytes = MaxBytes)
    {
        var normalized = format is "DIB" or "CF_BITMAP";
        byte[] bytes = input;
        if (normalized)
        {
            using var bitmap = DibCodec.Decode(input);
            bytes = await EncodeAsync(bitmap, BitmapEncoder.PngEncoderId);
        }
        if (bytes.Length > maxBytes) throw new InvalidDataException("Image exceeds byte limit");
        using var stream = await ToStreamAsync(bytes);
        var decoder = await BitmapDecoder.CreateAsync(stream);
        var mime = decoder.DecoderInformation.CodecId == BitmapDecoder.PngDecoderId ? "image/png" : decoder.DecoderInformation.CodecId == BitmapDecoder.JpegDecoderId ? "image/jpeg" : null;
        // Installed Windows WIC WebP extensions may supply a different codec ID.
        if (mime is null && bytes.Length >= 12 && System.Text.Encoding.ASCII.GetString(bytes, 0, 4) == "RIFF" && System.Text.Encoding.ASCII.GetString(bytes, 8, 4) == "WEBP") mime = "image/webp";
        if (mime is null) throw new InvalidDataException("Unsupported image encoding");
        ValidateDimensions(decoder.OrientedPixelWidth, decoder.OrientedPixelHeight);
        var hash = HistoryRepository.Hash(bytes);
        await AtomicWriteAsync(OriginalPath(hash), bytes);
        await MakeThumbnailAsync(decoder, hash);
        return new(hash, mime, (int)decoder.OrientedPixelWidth, (int)decoder.OrientedPixelHeight, bytes.Length, format, normalized ? "normalized" : "original");
    }
    internal static void ValidateDimensions(uint width, uint height)
    { if (width == 0 || height == 0 || (long)width * height > MaxPixels) throw new InvalidDataException("Image exceeds pixel limit"); }
    private async Task MakeThumbnailAsync(BitmapDecoder decoder, string hash)
    {
        if (File.Exists(ThumbnailPath(hash))) return;
        var scale = Math.Min(1d, 256d / Math.Max(decoder.OrientedPixelWidth, decoder.OrientedPixelHeight));
        var transform = new BitmapTransform { ScaledWidth = Math.Max(1, (uint)(decoder.PixelWidth * scale)), ScaledHeight = Math.Max(1, (uint)(decoder.PixelHeight * scale)) };
        using var bitmap = await decoder.GetSoftwareBitmapAsync(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Straight, transform, ExifOrientationMode.RespectExifOrientation, ColorManagementMode.ColorManageToSRgb);
        await AtomicWriteAsync(ThumbnailPath(hash), await EncodeAsync(bitmap, BitmapEncoder.PngEncoderId));
    }
    internal async Task EnsureThumbnailAsync(string hash)
    {
        if (File.Exists(ThumbnailPath(hash))) return;
        using var file = File.OpenRead(OriginalPath(hash));
        using var stream = file.AsRandomAccessStream();
        var decoder = await BitmapDecoder.CreateAsync(stream); ValidateDimensions(decoder.PixelWidth, decoder.PixelHeight); await MakeThumbnailAsync(decoder, hash);
    }
    internal async Task<(byte[] Png, byte[] Dib, string? FilePath)> PrepareClipboardAsync(HistoryItem item, bool includeFile = false)
    {
        var bytes = await File.ReadAllBytesAsync(OriginalPath(item.BlobId!));
        if (bytes.Length > 100 * 1024 * 1024 || HistoryRepository.Hash(bytes) != item.BlobId) throw new InvalidDataException("Blob checksum mismatch");
        using var stream = await ToStreamAsync(bytes); var decoder = await BitmapDecoder.CreateAsync(stream);
        ValidateDimensions(decoder.OrientedPixelWidth, decoder.OrientedPixelHeight);
        using var bitmap = await decoder.GetSoftwareBitmapAsync(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Straight, new BitmapTransform(), ExifOrientationMode.RespectExifOrientation, ColorManagementMode.ColorManageToSRgb);
        byte[] png;
        if (item.Mime == "image/png") png = bytes;
        else
        {
            var compatible = SafePath("compatible", item.BlobId! + ".png");
            var checksum = Path.ChangeExtension(compatible, ".sha256");
            png = File.Exists(compatible) ? await File.ReadAllBytesAsync(compatible) : Array.Empty<byte>();
            if (!File.Exists(checksum) || HistoryRepository.Hash(png) != (await File.ReadAllTextAsync(checksum)).Trim())
            {
                png = await EncodeAsync(bitmap, BitmapEncoder.PngEncoderId);
                await AtomicWriteAsync(compatible, png);
                await File.WriteAllTextAsync(checksum, HistoryRepository.Hash(png));
            }
        }
        var dib = DibCodec.Encode(bitmap);
        var filePath = includeFile ? await ExportClipboardFileAsync(item, bytes) : null;
        return (png, dib, filePath);
    }

    private async Task<string> ExportClipboardFileAsync(HistoryItem item, byte[] bytes)
    {
        var extension = item.Mime switch
        {
            "image/jpeg" => ".jpg",
            "image/webp" => ".webp",
            _ => ".png"
        };
        var directory = Path.Combine(root, "clipboard-files");
        Directory.CreateDirectory(directory);
        var name = "clip-" + DateTime.Now.ToString("yyyy-MM-dd_HH-mm-ss", CultureInfo.InvariantCulture);
        var path = Path.Combine(directory, name + extension);
        for (var suffix = 2; File.Exists(path); suffix++)
            path = Path.Combine(directory, $"{name}-{suffix}{extension}");
        await AtomicWriteAsync(path, bytes);
        PruneClipboardFiles();
        return path;
    }

    internal void PruneClipboardFiles()
    {
        var directory = new DirectoryInfo(Path.Combine(root, "clipboard-files"));
        if (!directory.Exists) return;
        var cutoff = DateTime.UtcNow.AddDays(-1);
        // Keep the latest export available to the system clipboard across app restarts.
        var options = new EnumerationOptions { MatchCasing = MatchCasing.CaseInsensitive };
        foreach (var file in directory.EnumerateFiles("clip-*", options).OrderByDescending(file => file.LastWriteTimeUtc).Skip(1))
        {
            if (file.LastWriteTimeUtc >= cutoff) break;
            try { file.Delete(); }
            catch (IOException) { } // The shell can still have an export open.
            catch (UnauthorizedAccessException) { }
        }
    }
    internal async Task<SoftwareBitmap> LoadPreviewAsync(HistoryItem item, int maxWidth, int maxHeight)
    {
        if (maxWidth < 1 || maxHeight < 1 || maxWidth > 4096 || maxHeight > 4096)
            throw new ArgumentOutOfRangeException(nameof(maxWidth));
        // Hash directly from disk without retaining another full encoded copy in memory.
        using var file = File.OpenRead(OriginalPath(item.BlobId!));
        if (file.Length > 100L * 1024 * 1024 || Convert.ToHexString(await System.Security.Cryptography.SHA256.HashDataAsync(file))
            .ToLowerInvariant() != item.BlobId) throw new InvalidDataException("Blob checksum mismatch");
        file.Position = 0;
        using var stream = file.AsRandomAccessStream();
        var decoder = await BitmapDecoder.CreateAsync(stream);
        ValidateDimensions(decoder.OrientedPixelWidth, decoder.OrientedPixelHeight);
        var scale = Math.Min(1d, Math.Min((double)maxWidth / decoder.OrientedPixelWidth, (double)maxHeight / decoder.OrientedPixelHeight));
        var transform = new BitmapTransform
        {
            ScaledWidth = Math.Max(1, (uint)(decoder.PixelWidth * scale)),
            ScaledHeight = Math.Max(1, (uint)(decoder.PixelHeight * scale))
        };
        return await decoder.GetSoftwareBitmapAsync(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Premultiplied,
            transform, ExifOrientationMode.RespectExifOrientation, ColorManagementMode.ColorManageToSRgb);
    }
    internal async Task AtomicWriteAsync(string destination, byte[] bytes)
    {
        if (File.Exists(destination))
        {
            if (HistoryRepository.Hash(await File.ReadAllBytesAsync(destination)) == HistoryRepository.Hash(bytes)) return;
        }
        var temp = Path.Combine(root, "tmp", Guid.NewGuid().ToString("N"));
        try
        {
            await using (var file = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None, 81920, FileOptions.Asynchronous | FileOptions.WriteThrough))
            { await file.WriteAsync(bytes); file.Flush(true); }
            if (HistoryRepository.Hash(await File.ReadAllBytesAsync(temp)) != HistoryRepository.Hash(bytes)) throw new InvalidDataException();
            File.Move(temp, destination, true);
        }
        finally { if (File.Exists(temp)) File.Delete(temp); }
    }
    internal void CollectOrphans(HashSet<string> liveHashes)
    {
        foreach (var file in Directory.EnumerateFiles(Path.Combine(root, "tmp"))) File.Delete(file);
        foreach (var folder in new[] { "blobs", "thumbs", "compatible" })
            foreach (var file in Directory.EnumerateFiles(Path.Combine(root, folder)))
                if (!liveHashes.Contains(Path.GetFileNameWithoutExtension(file))) File.Delete(file);
    }
    private static async Task<InMemoryRandomAccessStream> ToStreamAsync(byte[] bytes)
    {
        var stream = new InMemoryRandomAccessStream();
        try { await stream.WriteAsync(bytes.AsBuffer()); stream.Seek(0); return stream; }
        catch { stream.Dispose(); throw; }
    }
    internal static async Task<byte[]> EncodeAsync(SoftwareBitmap bitmap, Guid encoderId)
    {
        using var stream = new InMemoryRandomAccessStream(); var encoder = await BitmapEncoder.CreateAsync(encoderId, stream); encoder.SetSoftwareBitmap(bitmap); await encoder.FlushAsync();
        stream.Seek(0); var bytes = new byte[checked((int)stream.Size)]; await stream.ReadAsync(bytes.AsBuffer(), (uint)bytes.Length, InputStreamOptions.None); return bytes;
    }
}
