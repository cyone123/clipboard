using System.Security.Cryptography;

namespace Clip.Lan;

public sealed class BlobTransfer
{
    private readonly string root;
    private readonly SemaphoreSlim serial = new(1, 1);
    public BlobTransfer(string directory) { root = directory; Directory.CreateDirectory(root); }
    private string PathFor(Change asset) { asset.Validate(); Protocol.Require(asset.Kind == "upsert"); return Path.Combine(root, asset.PayloadHash! + ".part"); }
    public void Reset(Change asset) => File.Delete(PathFor(asset));
    public long Offset(Change asset)
    {
        var path = PathFor(asset); if (!File.Exists(path)) return 0;
        if (new FileInfo(path).Length >= asset.ByteSize) { File.Delete(path); return 0; } return new FileInfo(path).Length;
    }
    public async Task<bool> Append(Change asset, long offset, byte[] bytes, Func<string, Task> install, CancellationToken token)
    {
        await serial.WaitAsync(token);
        try
        {
            Protocol.Require(bytes.Length is > 0 and <= Protocol.ChunkSize && offset >= 0 && offset + bytes.Length <= asset.ByteSize);
            var path = PathFor(asset); var current = Offset(asset); Protocol.Require(offset == current);
            if (!File.Exists(path))
            {
                var files = Directory.GetFiles(root, "*.part");
                foreach (var file in files.Where(f => File.GetLastWriteTimeUtc(f) < DateTime.UtcNow.AddDays(-1))) File.Delete(file);
                Protocol.Require(Directory.GetFiles(root, "*.part").Length < 16 && Directory.GetFiles(root, "*.part").Sum(p => new FileInfo(p).Length) + asset.ByteSize <= 128L * 1024 * 1024);
            }
            var drive = new DriveInfo(Path.GetPathRoot(Path.GetFullPath(root))!);
            if (drive.AvailableFreeSpace < asset.ByteSize - current + 16L * 1024 * 1024) throw new IOException("Insufficient LAN staging space");
            await using (var file = new FileStream(path, FileMode.OpenOrCreate, FileAccess.Write, FileShare.None)) { file.Position = current; await file.WriteAsync(bytes, token); file.Flush(true); }
            if (offset + bytes.Length != asset.ByteSize) return false;
            bool valid;
            await using (var file = File.OpenRead(path)) valid = Convert.ToHexString(await SHA256.HashDataAsync(file, token)).ToLowerInvariant() == asset.PayloadHash;
            if (!valid) { File.Delete(path); throw new InvalidDataException("Blob hash mismatch"); }
            await install(path); File.Delete(path); return true;
        }
        finally { serial.Release(); }
    }
}
