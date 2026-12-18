using System.ComponentModel;

namespace Clip;

internal sealed partial class HistoryService
{
    private readonly IClipboardCapture clipboard;
    internal HistoryRepository Repository { get; }
    internal ImageStore Images { get; }
    internal Func<string>? LanDiagnostic { get; set; }
    internal Task Ready { get; }
    private readonly SemaphoreSlim serial = new(1, 1);
    private readonly CaptureQueue captures;
    private uint lastProcessed;
    private bool stopping;
    private volatile string? collectionSession;
    private readonly Func<long> clock;
    private readonly bool disableCapture;
    private readonly Action<string, Exception> log;
    private int pasteInFlight;
    private (QueuePasteLease Lease, IDisposable Fence)? activePaste;
    internal AppSettings Settings { get; private set; }
    internal bool Paused => Settings.Paused;
    internal bool QueueCollecting => remote?.State.QueueCollecting ?? (collectionSession is not null);
    internal event Action? Changed;
    internal event Action<string>? Status;
    internal event Action<string>? ExternalCaptured;

    internal HistoryService(IClipboardCapture clipboard, HistoryRepository repository, ImageStore? images = null,
        Func<long>? clock = null, bool disableCapture = false, Action<string, Exception>? log = null)
    {
        this.clipboard = clipboard; Repository = repository;
        Images = images ?? new(); this.clock = clock ?? (() => Environment.TickCount64);
        this.disableCapture = disableCapture; this.log = log ?? Diagnostics.Log;
        captures = new CaptureQueue(ProcessPayloadAsync);
        Settings = AppSettings.Load(Repository.GetSetting("preferences"));
        var queue = Repository.GetQueueState();
        collectionSession = queue.Collecting ? queue.Session : null;
        clipboard.MaxImageBytes = Settings.SingleImageMiB * 1024 * 1024;
        Ready = Task.Run(() =>
        {
            try
            {
                EnforceHistoryLimits();
                Images.CollectOrphans(Repository.LiveBlobHashes());
                Images.PruneClipboardFiles();
            }
            catch (Exception ex) { this.log("blob-recovery", ex); }
        });
    }

    internal async Task CaptureAsync()
    {
        // Admission and reading happen on the owning UI thread; accepted data is processed off it.
        for (var attempt = 0; attempt < 5; attempt++)
        {
            if (stopping || Paused || disableCapture) { lastProcessed = clipboard.CurrentSequence; return; }
            try
            {
                var completion = captures.Enqueue(remaining =>
                {
                    var payload = clipboard.Read(remaining, Settings.CaptureFiles);
                    if (payload is null || payload.Sequence == lastProcessed
                        || (string.IsNullOrEmpty(payload.Text) && payload.Image is null && payload.FilePaths is null)) return null;
                    lastProcessed = payload.Sequence;
                    return Settings.Excludes(payload.SourceName, payload.SourcePath) ? null
                        : payload with { CollectionSession = collectionSession, CopiedAtMilliseconds = clock() };
                });
                await completion;
                return;
            }
            catch (CaptureQueueFullException)
            {
                Status?.Invoke("捕获处理队列已满，本次内容未保存；请稍后重新复制。");
                return;
            }
            catch (OperationCanceledException) when (stopping) { return; }
            catch (Win32Exception)
            {
                if (attempt == 4) { Status?.Invoke("剪贴板暂时不可读取，已跳过本次捕获。"); return; }
                await Task.Delay(25 * (attempt + 1));
            }
            catch (Exception ex) { log("clipboard-read", ex); Status?.Invoke("当前剪贴板格式不可读取，已跳过。"); return; }
        }
    }
    private async Task ProcessPayloadAsync(ClipboardPayload payload)
    {
        await serial.WaitAsync().ConfigureAwait(false);
        try
        {
            await Ready.ConfigureAwait(false);
            // Recheck privacy settings after waiting for earlier captures/settings changes.
            if (Paused || Settings.Excludes(payload.SourceName, payload.SourcePath)) return;
            var automatic = Settings.QueueCollectionMode == "Automatic"
                ? new AutomaticQueueCapture(payload.CopiedAtMilliseconds, Settings.AutoQueueIntervalSeconds) : null;
            HistoryItem captured;
            if (payload.FilePaths is { } paths)
            {
                if (!Settings.CaptureFiles) return;
                var text = string.Join('\n', paths);
                Repository.Upsert("files:" + HistoryRepository.Hash(System.Text.Encoding.UTF8.GetBytes(text)),
                    "files", text, null, null, 0, 0, 0, "CF_HDROP", "original", payload.SourceName);
                EnforceLimits();
                Changed?.Invoke();
                return;
            }
            if (payload.Image is not null)
            {
                if (Images.OriginalBytes > Settings.ImageBudgetMiB * 1024L * 1024)
                { Status?.Invoke("图片占用已达上限，请先同步或整理收藏、队列及待传输内容。"); return; }
                var drive = new DriveInfo(Path.GetPathRoot(HistoryRepository.DataDirectory)!);
                if (drive.AvailableFreeSpace < Math.Max(payload.Image.Length * 3L, 100L * 1024 * 1024)) throw new IOException("Low storage");
                var image = await Images.ImportAsync(payload.Image, payload.Format!, Settings.SingleImageMiB * 1024 * 1024).ConfigureAwait(false);
                captured = Repository.Upsert("image:" + image.Hash, "image", null, image.Hash, image.Mime, image.Width, image.Height, image.Bytes, image.Format, image.Representation, payload.SourceName, payload.CollectionSession, automatic);
            }
            else captured = Repository.Upsert("text:" + HistoryRepository.Hash(System.Text.Encoding.UTF8.GetBytes(payload.Text!)), "text", payload.Text,
                null, null, 0, 0, 0, null, "original", payload.SourceName, payload.CollectionSession, automatic);
            UpdateCollectionSession();
            EnforceLimits();
            Changed?.Invoke();
            ExternalCaptured?.Invoke(captured.ContentId);
        }
        catch (InvalidDataException ex) { log("image-validation", ex); Status?.Invoke("图片格式不受支持、已损坏或超过安全上限，未保存。"); }
        catch (Exception ex) { log("capture", ex); Status?.Invoke("历史保存失败，请检查磁盘空间。"); }
        finally { serial.Release(); }
    }
    private bool EnforceHistoryLimits()
    {
        var keepSince = Settings.HistoryRetentionDays == 0 ? (long?)null
            : DateTimeOffset.UtcNow.AddDays(-Settings.HistoryRetentionDays).ToUnixTimeMilliseconds();
        return Repository.EnforceLimits(Settings.HistoryLimit, Settings.ImageBudgetMiB * 1024L * 1024, keepSince);
    }
    private void EnforceLimits()
    {
        var queueCleanup = Repository.TakeQueueCleanupRequest();
        var changed = EnforceHistoryLimits();
        if (changed || queueCleanup)
            Images.CollectOrphans(Repository.LiveBlobHashes());
        if (Repository.Statistics().ImageBytes > Settings.ImageBudgetMiB * 1024L * 1024) Status?.Invoke("收藏图片已超过容量上限；请手动管理收藏，自动清理不会删除收藏。");
    }
    internal Task CleanExpiredHistoryAsync() => captures.RunAsync(async () =>
    {
        await serial.WaitAsync().ConfigureAwait(false);
        try
        {
            await Ready.ConfigureAwait(false);
            if (Settings.HistoryRetentionDays != 0 && EnforceHistoryLimits())
            {
                Images.CollectOrphans(Repository.LiveBlobHashes());
                Changed?.Invoke();
            }
        }
        finally { serial.Release(); }
    });

    internal async Task<(byte[] Png, byte[] Dib, string? FilePath)> PrepareClipboardImageAsync(HistoryItem item)
    {
        await serial.WaitAsync().ConfigureAwait(false);
        try
        {
            await Ready.ConfigureAwait(false);
            return await Images.PrepareClipboardAsync(item, Settings.PasteImagesAsFiles).ConfigureAwait(false);
        }
        finally { serial.Release(); }
    }
    internal async Task<string> EnsureThumbnailAsync(string hash)
    {
        // Share the mutation gate with import/cleanup so temporary files cannot be collected
        // while an on-demand thumbnail is being written.
        await serial.WaitAsync().ConfigureAwait(false);
        try
        {
            await Ready.ConfigureAwait(false);
            await Images.EnsureThumbnailAsync(hash).ConfigureAwait(false);
            return Images.ThumbnailPath(hash);
        }
        finally { serial.Release(); }
    }
    internal async Task<string> EnsureDisplayImageAsync(string hash, long bytes)
    {
        if (!ImageStore.ShouldUseThumbnail(bytes)) return Images.OriginalPath(hash);
        return await EnsureThumbnailAsync(hash).ConfigureAwait(false);
    }
    internal Task InstallLanAsync(Clip.Lan.Change asset, string path, CancellationToken token) => captures.RunAsync(async () =>
    {
        await serial.WaitAsync(token).ConfigureAwait(false);
        try
        {
            await Ready.ConfigureAwait(false);
            if (asset.ContentId.StartsWith("text:")) Repository.StoreText(asset.PayloadHash!, await File.ReadAllBytesAsync(path, token));
            else
            {
                if (asset.ByteSize > Settings.SingleImageMiB * 1024L * 1024 || asset.Width * (long)asset.Height > ImageStore.MaxPixels) throw new InvalidDataException("Image exceeds local limit");
                var image = await Images.ImportAsync(await File.ReadAllBytesAsync(path, token), "LAN", Settings.SingleImageMiB * 1024 * 1024);
                Repository.InstallLanImage(asset, image);
            }
            EnforceLimits(); Changed?.Invoke();
        }
        finally { serial.Release(); }
    });
    internal Task SaveSettingsAsync(AppSettings settings) => remote is not null ? SaveRemoteSettingsAsync(settings) : captures.RunAsync(async () =>
    {
        await serial.WaitAsync().ConfigureAwait(false);
        try
        {
            await Ready.ConfigureAwait(false); var validated = settings.Validate();
            Repository.SetSetting("preferences", validated.Serialize());
            if (Settings.QueueCollectionMode != validated.QueueCollectionMode || Settings.AutoQueueIntervalSeconds != validated.AutoQueueIntervalSeconds)
            {
                Repository.ResetAutomaticGrouping();
                if (Settings.QueueCollectionMode != validated.QueueCollectionMode) Repository.SetQueueCollecting(false);
            }
            Settings = validated; clipboard.MaxImageBytes = Settings.SingleImageMiB * 1024 * 1024;
            UpdateCollectionSession(); EnforceLimits();
        }
        finally { serial.Release(); }
        Changed?.Invoke();
    });
    internal Task MutateAsync(Action<HistoryRepository> change) => remote is null
        ? captures.RunAsync(() => MutateCoreAsync(change))
        : throw new InvalidOperationException("界面写操作必须通过后台命令执行。");
    private async Task MutateCoreAsync(Action<HistoryRepository> change)
    {
        await serial.WaitAsync().ConfigureAwait(false);
        try { await Ready.ConfigureAwait(false); await Task.Run(() => { change(Repository); UpdateCollectionSession(); EnforceLimits(); Images.CollectOrphans(Repository.LiveBlobHashes()); }).ConfigureAwait(false); }
        finally { serial.Release(); }
        Changed?.Invoke();
    }
    internal async Task DrainAsync()
    {
        stopping = true;
        await captures.StopAsync();
        await serial.WaitAsync(); serial.Release();
        await Ready;
    }
    internal Task SetQueueCollectingAsync(bool collecting, bool reset = false)
    {
        if (!collecting) collectionSession = null;
        return ChangeQueueAsync(r => r.SetQueueCollecting(collecting, reset,
            automaticStart: Settings.QueueStartBehavior == "Auto"));
    }
    internal async Task<QueuePasteLease?> BeginQueuePasteAsync()
    {
        if (Interlocked.CompareExchange(ref pasteInFlight, 1, 0) != 0) return null;
        IDisposable? fence = null;
        try
        {
            collectionSession = null;
            // The FIFO fence includes every accepted earlier copy, then parks later copies
            // until the cursor commit. Slow imports cannot switch the queue under a paste.
            fence = await captures.PauseAfterPendingAsync().ConfigureAwait(false);
            QueuePasteLease? lease = null;
            await MutateCoreAsync(r => { r.SetQueueCollecting(false); lease = r.BeginQueuePaste(); }).ConfigureAwait(false);
            if (lease is null) { fence.Dispose(); Interlocked.Exchange(ref pasteInFlight, 0); return null; }
            activePaste = (lease, fence);
            return lease;
        }
        catch { fence?.Dispose(); Interlocked.Exchange(ref pasteInFlight, 0); throw; }
    }
    internal async Task FinishQueuePasteAsync(QueuePasteLease lease, bool triggered)
    {
        var active = activePaste;
        if (active is null || active.Value.Lease != lease) throw new InvalidOperationException("队列粘贴请求已失效。");
        try { await MutateCoreAsync(r => r.FinishQueuePaste(lease, triggered)).ConfigureAwait(false); }
        finally
        {
            activePaste = null; active.Value.Fence.Dispose(); Interlocked.Exchange(ref pasteInFlight, 0);
        }
    }
    internal Task ChangeQueueAsync(Action<HistoryRepository> change) => MutateAsync(change);
    internal Task RestorePreviousQueueAsync() => ChangeQueueAsync(r => r.RestorePreviousQueue());
    private void UpdateCollectionSession()
    { var queue = Repository.GetQueueState(); collectionSession = queue.Collecting ? queue.Session : null; }
}

internal static class Diagnostics
{
    internal static void Log(string operation, Exception error)
    {
        try
        {
            var path = Path.Combine(HistoryRepository.DataDirectory, "diagnostics.log");
            if (File.Exists(path) && new FileInfo(path).Length > 512 * 1024) File.WriteAllText(path, "");
            // Error messages can contain private paths or data. Record type/HResult only.
            File.AppendAllText(path, $"{DateTimeOffset.UtcNow:O} {operation} {error.GetType().Name} 0x{error.HResult:X8}\n");
        }
        catch { /* Diagnostics must never break capture. */ }
    }
}
