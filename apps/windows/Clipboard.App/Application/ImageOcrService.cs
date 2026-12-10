using System.Runtime.InteropServices;
using System.Runtime.InteropServices.WindowsRuntime;
using Microsoft.ML.OnnxRuntime;
using RapidOcrNet;
using SkiaSharp;

namespace Clip;

internal enum OcrAvailability { Disabled, Preparing, Ready, Failed }

// Public-facing state is owned by the window's dispatcher. Model I/O and inference
// share a worker gate so that disabling recognition can safely retire its sessions.
internal sealed class ImageOcrService(OcrModelStore models, ImageStore images) : IAsyncDisposable
{
    private static readonly RapidOcrOptions RecognitionOptions = RapidOcrOptions.Default with
    {
        ImgResize = 2560,
        RecMaxDegreeOfParallelism = Math.Clamp(Environment.ProcessorCount / 4, 1, 3)
    };

    private sealed class Session
    {
        private readonly CancellationTokenSource cancellation = new();
        internal CancellationToken Token { get; }
        internal RapidOcr? Engine { get; set; }
        internal Session() => Token = cancellation.Token;
        internal void Cancel() => cancellation.Cancel();
        internal void Dispose() { Engine?.Dispose(); cancellation.Dispose(); }
    }

    private readonly SemaphoreSlim worker = new(1, 1);
    private Session? session;
    private Task retirement = Task.CompletedTask;
    internal OcrAvailability Availability { get; private set; }
    internal int Percent { get; private set; }
    internal event Action? Changed;

    internal void SetEnabled(bool enabled)
    {
        if (enabled == (session is not null)) return;
        if (enabled)
        {
            session = new();
            _ = PrepareAsync(session);
        }
        else
        {
            RetireSession();
            Availability = OcrAvailability.Disabled;
            Changed?.Invoke();
        }
    }

    internal void Retry()
    {
        if (session is { } current && Availability == OcrAvailability.Failed) _ = PrepareAsync(current);
    }

    private async Task PrepareAsync(Session current)
    {
        Percent = 0;
        Availability = OcrAvailability.Preparing;
        Changed?.Invoke();
        IProgress<int> progress = new Progress<int>(percent =>
        {
            if (session != current || Availability != OcrAvailability.Preparing) return;
            Percent = percent;
            Changed?.Invoke();
        });
        try
        {
            await Task.Run(async () =>
            {
                await worker.WaitAsync(current.Token).ConfigureAwait(false);
                try
                {
                    var previous = 0;
                    await models.PrepareAsync(bytes =>
                    {
                        var percent = (int)(100 * bytes / OcrModelStore.DownloadBytes);
                        if (percent == previous) return;
                        previous = percent;
                        progress.Report(percent);
                    }, current.Token).ConfigureAwait(false);
                }
                finally { worker.Release(); }
            }, current.Token);
            if (session != current) return;
            Availability = OcrAvailability.Ready;
        }
        catch (OperationCanceledException) when (current.Token.IsCancellationRequested) { return; }
        catch (Exception ex)
        {
            Diagnostics.Log("ocr-models", ex);
            if (session != current) return;
            Availability = OcrAvailability.Failed;
        }
        Changed?.Invoke();
    }

    internal Task<string> RecognizeAsync(HistoryItem item)
    {
        if (session is not { } current || Availability != OcrAvailability.Ready)
            throw new InvalidOperationException("OCR models are not ready");
        return Task.Run(async () =>
        {
            await worker.WaitAsync(current.Token).ConfigureAwait(false);
            try
            {
                // Keep 4K screenshots sharp without decoding more than about 9 MP for OCR.
                var scale = Math.Min(1, Math.Sqrt(9_000_000d / ((long)item.Width * item.Height)));
                var maxSide = Math.Clamp((int)(Math.Max(item.Width, item.Height) * scale), 1, 4096);
                using var image = await images.LoadPreviewAsync(item, maxSide, maxSide).ConfigureAwait(false);
                current.Token.ThrowIfCancellationRequested();
                var info = new SKImageInfo(image.PixelWidth, image.PixelHeight, SKColorType.Bgra8888, SKAlphaType.Opaque);
                var pixels = new byte[info.BytesSize];
                image.CopyToBuffer(pixels.AsBuffer());
                return RecognizePixels(current, info, pixels);
            }
            finally { worker.Release(); }
        }, current.Token);
    }

    private string RecognizePixels(Session current, SKImageInfo info, byte[] pixels)
    {
        var colors = MemoryMarshal.Cast<byte, uint>(pixels.AsSpan());
        // Windows supplies premultiplied BGRA. Only transparent pixels need compositing.
        foreach (ref var color in colors)
        {
            var background = 255 - (color >> 24);
            if (background != 0) color = (color | 0xff000000) + background * 0x00010101;
        }

        var bounds = OcrImageLayout.FindContentBounds(colors, info.Width, info.Height);
        if (bounds.IsEmpty) return string.Empty;
        current.Token.ThrowIfCancellationRequested();
        var engine = current.Engine ??= InitializeEngine();
        var pin = GCHandle.Alloc(pixels, GCHandleType.Pinned);
        try
        {
            using var bitmap = new SKBitmap();
            if (!bitmap.InstallPixels(info, pin.AddrOfPinnedObject(), info.RowBytes))
                throw new InvalidDataException("Could not prepare image for OCR");

            using var cropped = new SKBitmap();
            var source = (bounds.Width != info.Width || bounds.Height != info.Height) && bitmap.ExtractSubset(cropped, bounds)
                ? cropped : bitmap;
            var result = engine.Detect(source, RecognitionOptions, current.Token);
            return OcrImageLayout.Format(result.TextBlocks);
        }
        finally { pin.Free(); }
    }

    private RapidOcr InitializeEngine()
    {
        var engine = new RapidOcr();
        try
        {
            using var options = RapidOcr.GetDefaultSessionOptions(Math.Clamp(Environment.ProcessorCount / 2, 1, 4));
            options.GraphOptimizationLevel = GraphOptimizationLevel.ORT_ENABLE_ALL;
            engine.InitModels(models.DetectionPath, models.OrientationPath, models.RecognitionPath, models.DictionaryPath, options);
            return engine;
        }
        catch { engine.Dispose(); throw; }
    }

    private void RetireSession()
    {
        if (session is not { } previous) return;
        session = null;
        previous.Cancel();
        var closing = Task.Run(async () =>
        {
            await worker.WaitAsync().ConfigureAwait(false);
            try { previous.Dispose(); }
            finally { worker.Release(); }
        });
        retirement = retirement.IsCompletedSuccessfully ? closing : Task.WhenAll(retirement, closing);
    }

    public async ValueTask DisposeAsync()
    {
        SetEnabled(false);
        await retirement;
    }
}
