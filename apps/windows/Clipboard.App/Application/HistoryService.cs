using System.ComponentModel;

namespace Clip;

internal sealed class HistoryService
{
    private readonly ClipboardAccess clipboard;
    internal HistoryRepository Repository { get; }
    internal ImageStore Images { get; } = new();
    private readonly Task recovery;
    private readonly SemaphoreSlim serial = new(1, 1);
    private readonly CaptureQueue captures;
    private uint lastProcessed;
    private bool stopping;
    private volatile string? collectionSession;
    internal AppSettings Settings { get; private set; }
    internal bool Paused => Settings.Paused;
    internal bool QueueCollecting => collectionSession is not null;
    internal event Action? Changed;
    internal event Action<string>? Status;

    internal HistoryService(ClipboardAccess clipboard, HistoryRepository repository)
    {
        this.clipboard = clipboard; Repository = repository;
        captures = new CaptureQueue(ProcessPayloadAsync);
        Settings = AppSettings.Load(Repository.GetSetting("preferences"));
        var queue = Repository.GetQueueState();
        collectionSession = queue.Collecting ? queue.Session : null;
        clipboard.MaxImageBytes = Settings.SingleImageMiB * 1024 * 1024;
        recovery = Task.Run(() => { try { Repository.EnforceLimits(Settings.HistoryLimit, Settings.ImageBudgetMiB * 1024L * 1024); Images.CollectOrphans(Repository.LiveBlobHashes()); } catch (Exception ex) { Diagnostics.Log("blob-recovery", ex); } });
    }

    internal async Task CaptureAsync()
    {
        // Admission and reading happen on the owning UI thread; accepted data is processed off it.
        for (var attempt = 0; attempt < 5; attempt++)
        {
            if (stopping || Paused || App.IsSmokeTest) { lastProcessed = ClipboardAccess.Sequence; return; }
            try
            {
                var completion = captures.Enqueue(remaining =>
                {
                    var payload = clipboard.Read(remaining);
                    if (payload is null || payload.Sequence == lastProcessed
                        || (string.IsNullOrEmpty(payload.Text) && payload.Image is null)) return null;
                    lastProcessed = payload.Sequence;
                    return Settings.Excludes(payload.SourceName, payload.SourcePath) ? null : payload with { CollectionSession = collectionSession };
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
            catch (Exception ex) { Diagnostics.Log("clipboard-read", ex); Status?.Invoke("当前剪贴板格式不可读取，已跳过。"); return; }
        }
    }
    private async Task ProcessPayloadAsync(ClipboardPayload payload)
    {
        await serial.WaitAsync().ConfigureAwait(false);
        try
        {
            await recovery.ConfigureAwait(false);
            // Recheck privacy settings after waiting for earlier captures/settings changes.
            if (Paused || Settings.Excludes(payload.SourceName, payload.SourcePath)) return;
            if (payload.Image is not null)
            {
                var drive = new DriveInfo(Path.GetPathRoot(HistoryRepository.DataDirectory)!);
                if (drive.AvailableFreeSpace < Math.Max(payload.Image.Length * 3L, 100L * 1024 * 1024)) throw new IOException("Low storage");
                var image = await Images.ImportAsync(payload.Image, payload.Format!, Settings.SingleImageMiB * 1024 * 1024).ConfigureAwait(false);
                Repository.Upsert("image:" + image.Hash, "image", null, image.Hash, image.Mime, image.Width, image.Height, image.Bytes, image.Format, image.Representation, payload.SourceName, payload.CollectionSession);
            }
            else Repository.Upsert("text:" + HistoryRepository.Hash(System.Text.Encoding.UTF8.GetBytes(payload.Text!)), "text", payload.Text,
                null, null, 0, 0, 0, null, "original", payload.SourceName, payload.CollectionSession);
            EnforceLimits();
            Changed?.Invoke();
        }
        catch (InvalidDataException ex) { Diagnostics.Log("image-validation", ex); Status?.Invoke("图片格式不受支持、已损坏或超过安全上限，未保存。"); }
        catch (Exception ex) { Diagnostics.Log("capture", ex); Status?.Invoke("历史保存失败，请检查磁盘空间。"); }
        finally { serial.Release(); }
    }
    private void EnforceLimits()
    {
        if (Repository.EnforceLimits(Settings.HistoryLimit, Settings.ImageBudgetMiB * 1024L * 1024)) Images.CollectOrphans(Repository.LiveBlobHashes());
        if (Repository.Statistics().ImageBytes > Settings.ImageBudgetMiB * 1024L * 1024) Status?.Invoke("收藏图片已超过容量上限；请手动管理收藏，自动清理不会删除收藏。");
    }
    internal async Task<string> EnsureThumbnailAsync(string hash)
    {
        // Share the mutation gate with import/cleanup so temporary files cannot be collected
        // while an on-demand thumbnail is being written.
        await serial.WaitAsync().ConfigureAwait(false);
        try
        {
            await recovery.ConfigureAwait(false);
            await Images.EnsureThumbnailAsync(hash).ConfigureAwait(false);
            return Images.ThumbnailPath(hash);
        }
        finally { serial.Release(); }
    }
    internal async Task SaveSettingsAsync(AppSettings settings)
    {
        await serial.WaitAsync();
        try
        {
            await recovery; var validated = settings.Validate();
            await Task.Run(() => Repository.SetSetting("preferences", validated.Serialize()));
            Settings = validated; clipboard.MaxImageBytes = Settings.SingleImageMiB * 1024 * 1024;
            await Task.Run(EnforceLimits);
        }
        finally { serial.Release(); }
        Changed?.Invoke();
    }
    internal async Task MutateAsync(Action<HistoryRepository> change)
    {
        await serial.WaitAsync();
        try { await recovery; await Task.Run(() => { change(Repository); EnforceLimits(); Images.CollectOrphans(Repository.LiveBlobHashes()); }); }
        finally { serial.Release(); }
        Changed?.Invoke();
    }
    internal async Task DrainAsync()
    {
        stopping = true;
        await captures.StopAsync();
        await serial.WaitAsync(); serial.Release();
        await recovery;
    }
    internal async Task SetQueueCollectingAsync(bool collecting, bool reset = false)
    {
        if (!collecting)
        {
            collectionSession = null;
            // Finish copies admitted while collection was enabled before closing that session.
            await captures.DrainAsync();
        }
        await ChangeQueueAsync(r => r.SetQueueCollecting(collecting, reset));
    }
    internal async Task<QueuePasteLease?> BeginQueuePasteAsync()
    {
        // Closing collection drains copies already admitted, including slow image imports,
        // before selecting the next snapshot. No new external copy joins this session.
        if (QueueCollecting) await SetQueueCollectingAsync(false);
        QueuePasteLease? lease = null;
        await ChangeQueueAsync(r => lease = r.BeginQueuePaste());
        return lease;
    }
    internal async Task ChangeQueueAsync(Action<HistoryRepository> change)
    {
        await MutateAsync(r =>
        {
            change(r);
            var queue = r.GetQueueState();
            collectionSession = queue.Collecting ? queue.Session : null;
        });
    }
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
