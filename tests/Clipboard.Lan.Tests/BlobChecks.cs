using Clip.Lan;

internal static class BlobChecks
{
    public static async Task Run(Action<bool, string> check)
    {
        var root = Path.Combine(Path.GetTempPath(), "ClipBlobChecks", Protocol.Id());
        var bytes = Protocol.Utf8(new string('x', 600000)); var hash = Protocol.Hash(bytes);
        var asset = new Change(1, Protocol.Id(), Protocol.Id(), 1, 1, "upsert", "text:" + hash, [Protocol.Id()], 0, false, hash, bytes.Length, "text/plain");
        var transfer = new BlobTransfer(root); var installs = 0;
        Task Install(string path) { check(File.ReadAllBytes(path).SequenceEqual(bytes), "verified staged bytes unchanged"); installs++; return Task.CompletedTask; }
        check(!await transfer.Append(asset, 0, bytes[..262144], Install, default) && installs == 0, "partial blob cannot materialize history");
        transfer = new BlobTransfer(root); check(transfer.Offset(asset) == 262144, "new transfer instance resumes durable partial file");
        var rejected = false; try { await transfer.Append(asset, 0, [1], Install, default); } catch (InvalidDataException) { rejected = true; }
        check(rejected, "unexpected range offset cannot corrupt staging");
        await transfer.Append(asset, 262144, bytes[262144..524288], Install, default);
        check(await transfer.Append(asset, 524288, bytes[524288..], Install, default) && installs == 1 && Directory.GetFiles(root).Length == 0, "only final verified blob installs once and releases staging");
        var corrupt = bytes.ToArray(); corrupt[0] ^= 1; rejected = false;
        try { await transfer.Append(asset, 0, corrupt[..262144], Install, default); await transfer.Append(asset, 262144, corrupt[262144..524288], Install, default); await transfer.Append(asset, 524288, corrupt[524288..], Install, default); } catch (InvalidDataException) { rejected = true; }
        check(rejected && installs == 1 && transfer.Offset(asset) == 0, "checksum failure never installs and discards damaged staging");
        Directory.Delete(root);
    }
}
