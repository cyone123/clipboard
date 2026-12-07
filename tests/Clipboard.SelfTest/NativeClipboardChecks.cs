using Clip;
using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Text;

// Opt-in, separate process. A private noninteractive window station has its own
// clipboard: these tests never open the user's interactive clipboard or send input.
internal static class NativeClipboardChecks
{
    internal static void Run()
    {
        var originalStation = GetProcessWindowStation();
        var originalDesktop = GetThreadDesktop(GetCurrentThreadId());
        var station = CreateWindowStation("ClipClipboardTest_" + Guid.NewGuid().ToString("N"), 0, 0x000F037F, 0);
        if (station == 0 || station == originalStation) throw new Win32Exception(Marshal.GetLastWin32Error(), "Cannot isolate the clipboard test");
        nint desktop = 0, first = 0, second = 0;
        try
        {
            Require(SetProcessWindowStation(station));
            desktop = CreateDesktop("ClipTest", null, 0, 0, 0x000F01FF, 0);
            Require(desktop != 0 && SetThreadDesktop(desktop));
            first = CreateWindowEx(0, "STATIC", "Clip test", 0, 0, 0, 1, 1, 0, 0, 0, 0);
            second = CreateWindowEx(0, "STATIC", "External copy test", 0, 0, 0, 1, 1, 0, 0, 0, 0);
            Require(first != 0 && second != 0);
            var clipboard = new ClipboardAccess(first, () => ("test", null));
            var external = new ClipboardAccess(second, () => ("external-test", null));
            for (var i = 0; i < 8; i++)
            {
                clipboard.WriteText("synthetic queue item " + i);
                Check(clipboard.Read(4096) is null, "native text self-write is suppressed after CloseClipboard " + i);
            }
            var png = Convert.FromBase64String("iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mP8/x8AAwMCAO+aXioAAAAASUVORK5CYII=");
            var dib = new byte[128];
            BitConverter.GetBytes(124).CopyTo(dib, 0); BitConverter.GetBytes(1).CopyTo(dib, 4); BitConverter.GetBytes(-1).CopyTo(dib, 8);
            BitConverter.GetBytes((ushort)1).CopyTo(dib, 12); BitConverter.GetBytes((ushort)32).CopyTo(dib, 14);
            for (var i = 0; i < 3; i++)
            {
                clipboard.WriteImage(png, dib);
                Check(clipboard.Read(4096) is null, "native image self-write is suppressed after CloseClipboard " + i);
            }
            CheckImageFileClipboard(clipboard, second, png, dib);
            CheckFileHistory(clipboard, external, second);
            external.WriteText("synthetic queue item 7");
            Check(clipboard.Read(4096)?.Text == "synthetic queue item 7", "real external recopy of identical text is accepted");
            clipboard.WriteText("synthetic queue item 7");
            Check(clipboard.Read(4096) is null, "self-write after external recopy stays suppressed");
            Require(OpenClipboard(second));
            try { Require(GetClipboardData(1) != 0); } // Ask Windows to synthesize ANSI text.
            finally { CloseClipboard(); }
            Check(clipboard.Read(4096) is null, "Windows-synthesized text formats do not turn an own write into an external copy");
            CheckQueueConsumption(clipboard, external);
        }
        finally
        {
            if (second != 0) DestroyWindow(second);
            if (first != 0) DestroyWindow(first);
            SetProcessWindowStation(originalStation); SetThreadDesktop(originalDesktop);
            if (desktop != 0) CloseDesktop(desktop);
            CloseWindowStation(station);
        }
    }
    private static void CheckImageFileClipboard(ClipboardAccess clipboard, nint reader, byte[] png, byte[] dib)
    {
        var path = Path.Combine(Path.GetTempPath(), $"Clip-图片-{Guid.NewGuid():N}.png");
        File.WriteAllBytes(path, png);
        try
        {
            clipboard.WriteImage(png, dib, path);
            Require(OpenClipboard(reader));
            try
            {
                var drop = GetClipboardData(15);
                var effect = GetClipboardData(ClipboardAccess.RegisterClipboardFormat("Preferred DropEffect"));
                var name = new StringBuilder(1024);
                Check(drop != 0 && DragQueryFile(drop, uint.MaxValue, null, 0) == 1
                    && DragQueryFile(drop, 0, name, (uint)name.Capacity) == path.Length && name.ToString() == path,
                    "Windows Shell reads one Unicode file path from CF_HDROP");
                Check(effect != 0 && ReadDropEffect(effect) == 1, "image file drop requests a copy operation");
                Check(GetClipboardData(ClipboardAccess.RegisterClipboardFormat("PNG")) != 0 && GetClipboardData(17) != 0,
                    "file paste publishes PNG and DIBV5 alongside the file");
            }
            finally { CloseClipboard(); }
            Check(clipboard.Read(4096) is null, "file-capable image self-write is suppressed");
            clipboard.WriteImage(png, dib);
            Require(OpenClipboard(reader));
            try { Check(GetClipboardData(15) == 0, "image-only write clears the previous file drop format"); }
            finally { CloseClipboard(); }
        }
        finally { File.Delete(path); }
    }
    private static int ReadDropEffect(nint handle)
    {
        var data = GlobalLock(handle);
        Require(data != 0);
        try { return Marshal.ReadInt32(data); }
        finally { GlobalUnlock(handle); }
    }
    private static void CheckFileHistory(ClipboardAccess clipboard, ClipboardAccess external, nint writer)
    {
        var directory = Path.Combine(Path.GetTempPath(), "ClipNativeFileTest", Guid.NewGuid().ToString("N"));
        var repository = new HistoryRepository(directory);
        repository.UpsertText("已有文本", null);
        var settings = new AppSettings { QueueCollectionMode = "Automatic" };
        var service = new HistoryService(clipboard, repository, new ImageStore(directory));
        string[] paths = [Path.Combine(directory, "文件.txt"), Path.Combine(directory, "文件夹")];
        void Complete(Task task) => task.WaitAsync(TimeSpan.FromSeconds(10)).GetAwaiter().GetResult();
        try
        {
            Check(!AppSettings.Load("{}").CaptureFiles, "older preferences default to file capture off");
            external.WriteFiles(paths);
            Complete(service.CaptureAsync());
            Check(repository.Search(kind: "files").Count == 0, "file history is opt-in");
            Complete(service.SaveSettingsAsync(settings with { CaptureFiles = true }));
            external.WriteFiles(paths);
            Require(OpenClipboard(writer));
            try
            {
                var handle = GetClipboardData(ClipboardAccess.RegisterClipboardFormat("Preferred DropEffect"));
                var effect = GlobalLock(handle);
                Require(effect != 0);
                try { Marshal.WriteInt32(effect, 2); }
                finally { GlobalUnlock(handle); }
            }
            finally { CloseClipboard(); }
            Complete(service.CaptureAsync());
            Check(repository.Search(kind: "files").Count == 0, "native move-only clipboard is skipped");
            external.WriteFiles(paths);
            Complete(service.CaptureAsync());
            var item = repository.Search(kind: "files", query: "文件夹").Single();
            Check(item.Text!.Split('\n').SequenceEqual(paths) && repository.SearchSummaries(kind: "files").Single().FileCount == 2,
                "native multi-file history preserves order and Unicode, with a bounded summary");
            Check(repository.GetQueueRows().Count == 0, "file copies do not enter automatic queues");
            repository.AddToQueue([item.Id]);
            Check(repository.GetQueueRows().Count == 0, "file records do not enter manual queues");
            repository.EnableLan(Guid.NewGuid().ToString("N"));
            Check(repository.Changes([]).All(change => change.ContentId != item.ContentId)
                && repository.DavEvents(0).All(entry => entry.Event.ContentId != item.ContentId),
                "LAN and WebDAV enablement skip existing file history");
            external.WriteFiles([paths[0]]);
            Complete(service.CaptureAsync());
            var later = repository.Search(kind: "files").Single(row => row.Id != item.Id);
            repository.SetFavorite([item.Id], true);
            repository.Delete([later.Id]);
            Check(repository.Changes([]).All(change => !change.ContentId.StartsWith("files:"))
                && repository.DavEvents(0).All(entry => !entry.Event.ContentId.StartsWith("files:")),
                "file capture, favorite and delete produce no sync events");
            Complete(service.SaveSettingsAsync(settings));
            clipboard.WriteFiles(paths);
            Check(external.Read(4096, captureFiles: true)?.FilePaths?.SequenceEqual(paths) == true
                && clipboard.Read(4096, captureFiles: true) is null, "native file replay works and suppresses self-capture");
            var reopened = new HistoryRepository(directory);
            Check(!AppSettings.Load(reopened.GetSetting("preferences")).CaptureFiles
                && reopened.GetActive(item.Id)?.Favorite == true && reopened.Search(kind: "text").Count == 1,
                "disabling file capture preserves existing history and favorites");
        }
        finally { Complete(service.DrainAsync()); }
    }
    private static void CheckQueueConsumption(ClipboardAccess clipboard, ClipboardAccess external)
    {
        var directory = Path.Combine(Path.GetTempPath(), "ClipNativeQueueTest", Guid.NewGuid().ToString("N"));
        var repository = new HistoryRepository(directory);
        repository.SetSetting("preferences", new AppSettings { QueueCollectionMode = "Automatic" }.Serialize());
        long now = 0;
        var service = new HistoryService(clipboard, repository, new ImageStore(directory), () => now,
            log: (_, error) => throw new Exception("Native queue test failed", error));
        void Complete(Task task) => task.WaitAsync(TimeSpan.FromSeconds(10)).GetAwaiter().GetResult();
        try
        {
            external.WriteText("A"); Complete(service.CaptureAsync());
            now = 1000; external.WriteText("B"); Complete(service.CaptureAsync());
            var capturedHistory = repository.Search().ToArray();
            for (var i = 0; i < 2; i++)
            {
                var lease = service.BeginQueuePasteAsync().GetAwaiter().GetResult() ?? throw new Exception("Expected native paste lease");
                clipboard.WriteText(lease.Item.Text!);
                var ownNotification = service.CaptureAsync();
                Complete(service.FinishQueuePasteAsync(lease, true));
                Complete(ownNotification);
                Complete(service.CaptureAsync()); // Repeated notifications must remain ignored.
                Check(repository.GetQueueState().Count == 2 && repository.GetQueueState().Cursor == i + 1,
                    "real native own-write notification does not append consumed queue item " + i);
            }
            Check(service.BeginQueuePasteAsync().GetAwaiter().GetResult() is null && repository.GetQueueState().State == "Completed",
                "native automatic queue finishes after its original two entries instead of growing indefinitely");
            Check(repository.Search().SequenceEqual(capturedHistory), "native queue paste leaves history records and copy timestamps unchanged");
            now = 2000; external.WriteText("A"); Complete(service.CaptureAsync());
            Check(repository.GetQueueState() is { Count: 3, Cursor: 2 }, "real external recopy of a consumed item still appends normally");
            var retry = service.BeginQueuePasteAsync().GetAwaiter().GetResult() ?? throw new Exception("Expected recopy lease");
            now = 100000; clipboard.WriteText(retry.Item.Text!);
            var ownCopy = service.CaptureAsync();
            Complete(service.FinishQueuePasteAsync(retry, true)); Complete(ownCopy);
            now = 101000; external.WriteText("C"); Complete(service.CaptureAsync());
            Check(repository.GetQueueRows().Select(row => row.Title).SequenceEqual(new[] { "C" }) && repository.GetQueueState().HasPrevious,
                "native own-write notifications do not refresh automatic grouping time");
        }
        finally { Complete(service.DrainAsync()); }
    }
    private static void Check(bool value, string message)
    { if (!value) throw new Exception(message); Console.WriteLine("PASS " + message); }
    private static void Require(bool success) { if (!success) throw new Win32Exception(Marshal.GetLastWin32Error()); }
    [DllImport("user32.dll")] private static extern nint GetProcessWindowStation();
    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)] private static extern nint CreateWindowStation(string name, uint flags, uint access, nint security);
    [DllImport("user32.dll", SetLastError = true)] private static extern bool SetProcessWindowStation(nint station);
    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)] private static extern nint CreateDesktop(string name, string? device, nint mode, uint flags, uint access, nint security);
    [DllImport("user32.dll", SetLastError = true)] private static extern bool SetThreadDesktop(nint desktop);
    [DllImport("user32.dll")] private static extern nint GetThreadDesktop(uint thread);
    [DllImport("kernel32.dll")] private static extern uint GetCurrentThreadId();
    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)] private static extern nint CreateWindowEx(uint extended, string className, string title, uint style, int x, int y, int width, int height, nint parent, nint menu, nint instance, nint data);
    [DllImport("user32.dll")] private static extern bool DestroyWindow(nint window);
    [DllImport("user32.dll")] private static extern bool CloseDesktop(nint desktop);
    [DllImport("user32.dll")] private static extern bool CloseWindowStation(nint station);
    [DllImport("user32.dll", SetLastError = true)] private static extern bool OpenClipboard(nint window);
    [DllImport("user32.dll")] private static extern bool CloseClipboard();
    [DllImport("user32.dll")] private static extern nint GetClipboardData(uint format);
    [DllImport("shell32.dll", CharSet = CharSet.Unicode)] private static extern uint DragQueryFile(nint drop, uint index, StringBuilder? path, uint capacity);
    [DllImport("kernel32.dll")] private static extern nint GlobalLock(nint handle);
    [DllImport("kernel32.dll")] private static extern bool GlobalUnlock(nint handle);
}
