using System.ComponentModel;

namespace Clip;

internal sealed class HistoryService
{
    private readonly ClipboardAccess clipboard;
    internal HistoryRepository Repository { get; }
    private readonly SemaphoreSlim serial = new(1, 1);
    private uint lastProcessed;
    internal bool Paused { get; set; }
    internal event Action? Changed;
    internal event Action<string>? Status;

    internal HistoryService(ClipboardAccess clipboard, HistoryRepository repository)
    { this.clipboard = clipboard; Repository = repository; }

    internal async Task CaptureAsync()
    {
        // Read promptly on the owning UI thread. Processing is serialized off the UI thread.
        if (Paused) { lastProcessed = ClipboardAccess.Sequence; return; }
        ClipboardPayload? payload = null;
        for (var attempt = 0; attempt < 5; attempt++)
        {
            try { payload = clipboard.Read(); break; }
            catch (Win32Exception) { if (attempt == 4) { Status?.Invoke("剪贴板暂时不可读取，已跳过本次捕获。"); return; } await Task.Delay(25 * (attempt + 1)); }
        }
        if (payload is null || payload.Sequence == lastProcessed || string.IsNullOrEmpty(payload.Text)) return;
        lastProcessed = payload.Sequence;
        await serial.WaitAsync();
        try { await Task.Run(() => Repository.UpsertText(payload.Text, null)); Changed?.Invoke(); }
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
