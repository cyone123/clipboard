using System.Runtime.InteropServices;
using System.Runtime.InteropServices.WindowsRuntime;
using RapidOcrNet;
using SkiaSharp;

namespace Clip;

internal enum OcrAvailability { Disabled, Preparing, Ready, Failed }

// Public-facing state is owned by the window's dispatcher. Model I/O and inference
// share a worker gate so that disabling recognition can safely retire its sessions.
internal sealed class ImageOcrService(OcrModelStore models, ImageStore images) : IAsyncDisposable
{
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
                if (current.Engine is null)
                {
                    var engine = new RapidOcr();
                    try
                    {
                        engine.InitModels(models.DetectionPath, models.OrientationPath, models.RecognitionPath, models.DictionaryPath, numThread: 2);
                        current.Engine = engine;
                    }
                    catch { engine.Dispose(); throw; }
                }

                var info = new SKImageInfo(image.PixelWidth, image.PixelHeight, SKColorType.Bgra8888, SKAlphaType.Opaque);
                var pixels = new byte[info.BytesSize];
                image.CopyToBuffer(pixels.AsBuffer());
                // The decoder supplies premultiplied BGRA. Composite transparency onto white.
                for (var alpha = 3; alpha < pixels.Length; alpha += 4)
                {
                    var background = 255 - pixels[alpha];
                    pixels[alpha - 3] += (byte)background;
                    pixels[alpha - 2] += (byte)background;
                    pixels[alpha - 1] += (byte)background;
                    pixels[alpha] = 255;
                }
                var pin = GCHandle.Alloc(pixels, GCHandleType.Pinned);
                try
                {
                    using var bitmap = new SKBitmap();
                    if (!bitmap.InstallPixels(info, pin.AddrOfPinnedObject(), info.RowBytes))
                        throw new InvalidDataException("Could not prepare image for OCR");
                    var result = current.Engine.Detect(bitmap, RapidOcrOptions.Default with { ImgResize = 2560 }, current.Token);
                    return string.Join(Environment.NewLine, result.TextBlocks.Select(block => block.Text)).Trim();
                }
                finally { pin.Free(); }
            }
            finally { worker.Release(); }
        }, current.Token);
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
