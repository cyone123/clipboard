using System.ComponentModel;

namespace Clip;

internal sealed class HistoryService
{
    private readonly ClipboardAccess clipboard;
    internal HistoryRepository Repository { get; }
    internal ImageStore Images { get; } = new();
    private readonly Task recovery;
    private readonly SemaphoreSlim serial = new(1, 1);
    private uint lastProcessed;
    internal bool Paused { get; set; }
    internal event Action? Changed;
    internal event Action<string>? Status;

    internal HistoryService(ClipboardAccess clipboard, HistoryRepository repository)
    {
        this.clipboard = clipboard; Repository = repository;
        recovery=Task.Run(()=> {try {Images.CollectOrphans(Repository.LiveBlobHashes());}catch(Exception ex){Diagnostics.Log("blob-recovery",ex);} });
    }

    internal async Task CaptureAsync()
    {
        // Read promptly on the owning UI thread. Processing is serialized off the UI thread.
        if (Paused) { lastProcessed = ClipboardAccess.Sequence; return; }
        ClipboardPayload? payload = null;
        for (var attempt = 0; attempt < 5; attempt++)
        {
            try { payload = clipboard.Read(); break; }
            catch (Win32Exception) { if (attempt == 4) { Status?.Invoke("剪贴板暂时不可读取，已跳过本次捕获。"); return; } await Task.Delay(25 * (attempt + 1)); }
            catch(Exception ex){Diagnostics.Log("clipboard-read",ex);Status?.Invoke("当前剪贴板格式不可读取，已跳过。");return;}
        }
        if (payload is null || payload.Sequence == lastProcessed || (string.IsNullOrEmpty(payload.Text) && payload.Image is null)) return;
        lastProcessed = payload.Sequence;
        await serial.WaitAsync();
        try
        {
            await recovery;
            await Task.Run(async () =>
            {
                if(payload.Image is not null)
                {
                    var drive=new DriveInfo(Path.GetPathRoot(HistoryRepository.DataDirectory)!);
                    if(drive.AvailableFreeSpace<Math.Max(payload.Image.Length*3L,100L*1024*1024))throw new IOException("Low storage");
                    var image=await Images.ImportAsync(payload.Image,payload.Format!);
                    Repository.Upsert("image:"+image.Hash,"image",null,image.Hash,image.Mime,image.Width,image.Height,image.Bytes,image.Format,image.Representation,null);
                }
                else Repository.UpsertText(payload.Text!,null);
            });
            Changed?.Invoke();
        }
        catch(InvalidDataException ex){Diagnostics.Log("image-validation",ex);Status?.Invoke("图片格式不受支持、已损坏或超过安全上限，未保存。");}
        catch (Exception ex) { Diagnostics.Log("capture", ex); Status?.Invoke("历史保存失败，请检查磁盘空间。"); }
        finally { serial.Release(); }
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
