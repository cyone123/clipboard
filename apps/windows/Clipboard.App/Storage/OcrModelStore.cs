using System.Security.Cryptography;

namespace Clip;

internal sealed class OcrModelStore(string directory, HttpClient http)
{
    private const string Source = "https://www.modelscope.cn/models/RapidAI/RapidOCR/resolve/v3.10.0/";
    private sealed record Asset(string RelativeUrl, int Length, string Sha256)
    {
        internal string Name => Path.GetFileName(RelativeUrl);
    }

    internal const long DownloadBytes = 22_543_402;
    private static readonly Asset Detector = new("onnx/PP-OCRv5/det/ch_PP-OCRv5_det_mobile.onnx", 4_819_576,
        "4d97c44a20d30a81aad087d6a396b08f786c4635742afc391f6621f5c6ae78ae");
    private static readonly Asset Recognizer = new("onnx/PP-OCRv5/rec/ch_PP-OCRv5_rec_mobile.onnx", 16_631_306,
        "5825fc7ebf84ae7a412be049820b4d86d77620f204a041697b0494669b1742c5");
    private static readonly Asset Classifier = new("onnx/PP-OCRv5/cls/ch_PP-LCNet_x0_25_textline_ori_cls_mobile.onnx", 1_018_508,
        "54379ae5174d026780215fc748a7f31910dee36818e63d49e17dc598ecc82df7");
    private static readonly Asset Dictionary = new("paddle/PP-OCRv5/rec/ch_PP-OCRv5_rec_mobile/ppocrv5_dict.txt", 74_012,
        "d1979e9f794c464c0d2e0b70a7fe14dd978e9dc644c0e71f14158cdf8342af1b");

    internal string DetectionPath => Path.Combine(directory, Detector.Name);
    internal string RecognitionPath => Path.Combine(directory, Recognizer.Name);
    internal string OrientationPath => Path.Combine(directory, Classifier.Name);
    internal string DictionaryPath => Path.Combine(directory, Dictionary.Name);

    internal async Task PrepareAsync(Action<long> reportBytes, CancellationToken token)
    {
        Directory.CreateDirectory(directory);
        long completed = 0;
        foreach (var asset in new[] { Detector, Recognizer, Classifier, Dictionary })
        {
            token.ThrowIfCancellationRequested();
            var target = Path.Combine(directory, asset.Name);
            if (!await IsValidAsync(target, asset, token).ConfigureAwait(false))
                await DownloadAsync(asset, target, bytes => reportBytes(completed + bytes), token).ConfigureAwait(false);
            completed += asset.Length;
            reportBytes(completed);
        }
    }

    private static async Task<bool> IsValidAsync(string path, Asset asset, CancellationToken token)
    {
        if (!File.Exists(path)) return false;
        await using var file = File.OpenRead(path);
        return file.Length == asset.Length && Matches(await SHA256.HashDataAsync(file, token).ConfigureAwait(false), asset);
    }

    private async Task DownloadAsync(Asset asset, string target, Action<long> reportBytes, CancellationToken token)
    {
        var temporary = target + ".partial";
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
            timeout.CancelAfter(TimeSpan.FromMinutes(3));
            var downloadToken = timeout.Token;
            using var request = new HttpRequestMessage(HttpMethod.Get, Source + asset.RelativeUrl);
            request.Headers.UserAgent.ParseAdd("Clip-OCR/1.0");
            using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, downloadToken).ConfigureAwait(false);
            response.EnsureSuccessStatusCode();
            await using var input = await response.Content.ReadAsStreamAsync(downloadToken).ConfigureAwait(false);
            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            var buffer = new byte[64 * 1024];
            long total = 0;
            await using (var file = new FileStream(temporary, FileMode.Create, FileAccess.Write, FileShare.None, 4096, FileOptions.Asynchronous))
            {
                int count;
                while ((count = await input.ReadAsync(buffer, downloadToken).ConfigureAwait(false)) != 0)
                {
                    total += count;
                    if (total > asset.Length) throw new InvalidDataException("OCR asset length mismatch");
                    hash.AppendData(buffer, 0, count);
                    await file.WriteAsync(buffer.AsMemory(0, count), downloadToken).ConfigureAwait(false);
                    reportBytes(total);
                }
            }
            if (total != asset.Length || !Matches(hash.GetHashAndReset(), asset))
                throw new InvalidDataException("OCR asset checksum mismatch");
            downloadToken.ThrowIfCancellationRequested();
            File.Move(temporary, target, overwrite: true);
        }
        finally { File.Delete(temporary); }
    }

    private static bool Matches(byte[] hash, Asset asset) =>
        Convert.ToHexString(hash).Equals(asset.Sha256, StringComparison.OrdinalIgnoreCase);
}
