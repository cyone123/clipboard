using System.Diagnostics;
using System.Text.Json;

namespace Clip;

internal sealed partial class DesktopRuntime
{
    internal sealed class DiagnosticClipboard : IClipboardCapture, IClipboardWriter
    {
        public uint CurrentSequence { get; private set; }
        public int MaxImageBytes { get; set; }
        internal ClipboardPayload? Payload;
        internal string? WrittenText;
        internal bool PasteSucceeds = true;
        internal void Publish(string? text, byte[]? image = null, string[]? files = null)
        {
            CurrentSequence++;
            Payload = new(CurrentSequence, text, image, image is null ? null : "PNG", SourceName: "LifecycleTest", FilePaths: files);
        }
        public ClipboardPayload? Read(int maxPayloadBytes, bool captureFiles = false) => Payload;
        public void WriteText(string text) { WrittenText = text; Payload = null; }
        public void WriteImage(byte[] png, byte[] dib, string? filePath = null) { Payload = null; }
        public void WriteFiles(IReadOnlyList<string> paths) { Payload = null; }
    }

    internal async Task LifecycleCheckAsync(DiagnosticClipboard clipboard)
    {
        if (!App.IsLifecycleTest) throw new InvalidOperationException("Isolated diagnostic required");
        var samples = new List<object>();
        await Service.Ready;
        Require(Window is null && Host.ClipboardListening, "Startup created UI or lost clipboard listener");
        Sample("background", 0);
        await Service.SaveSettingsAsync(Service.Settings with { Paused = false, CaptureFiles = true, QueueStartBehavior = "Replace", VisualEffects = false });
        await ToggleQueueCollectionAsync();
        Require(Window is null && Service.QueueCollecting, "Background collection created UI");
        await CheckBackgroundCapture("startup");
        await ToggleQueueCollectionAsync();
        await CheckBackgroundQueue();
        var network = Lan ?? throw new InvalidOperationException("Isolated LAN unavailable");
        await network.EnableDirect();
        await CheckRealtimeWrite();
        var lifetime = HiddenLifetime;
        var realTimeout = Environment.GetCommandLineArgs().Contains("--lifecycle-real-timeout");
        HiddenLifetime = realTimeout ? lifetime : TimeSpan.FromMilliseconds(300);
        var references = new List<WeakReference>();
        var controls = new List<WeakReference>();
        for (var cycle = 1; cycle <= 20; cycle++)
        {
            await OpenAndHide(cycle);
            await Task.Delay(HiddenLifetime + TimeSpan.FromMilliseconds(500));
            Require(Window is null, $"Hidden panel did not close: visible={Window?.AppWindow.IsVisible}, pending={Window?.HasPendingOperation}, hiddenAt={hiddenAt}, releasing={releasing}");
            Require(Host.ClipboardListening && Native.IsWindow(Host.MessageHwnd), "Background message window was destroyed");
            if (cycle == 1)
            {
                await CheckBackgroundCapture("destroyed");
                await CheckBackgroundQueue();
                Require(network.Enabled && ReferenceEquals(network, Lan), "Panel teardown stopped or replaced LAN");
                await CheckRealtimeWrite();
                await CheckBackgroundTransfer();
            }
            Sample("destroyed-natural", cycle);
            if (realTimeout) HiddenLifetime = TimeSpan.FromMilliseconds(300);
        }
        // Collections are diagnostic only. Natural samples above remain separate.
        for (var pass = 0; pass < 3; pass++)
        {
            GC.Collect(); GC.WaitForPendingFinalizers(); GC.Collect();
            await Task.Delay(200);
        }
        Sample("destroyed-collected", 20);
        await File.WriteAllTextAsync(Path.Combine(AppContext.BaseDirectory, "lifecycle-result.json"),
            JsonSerializer.Serialize(new { HiddenLifetimeSeconds = lifetime.TotalSeconds, RealTimeout = realTimeout,
                RetainedPanels = references.Count(x => x.IsAlive), RetainedControls = controls.Count(x => x.IsAlive),
                RetainedControlIndices = controls.Select((reference, index) => new { reference.IsAlive, Index = index }).Where(x => x.IsAlive).Select(x => x.Index),
                Samples = samples }, new JsonSerializerOptions { WriteIndented = true }));
        Require(references.All(x => !x.IsAlive), "Destroyed panels remain reachable");
        Require(controls.All(x => !x.IsAlive), "Destroyed settings controls remain reachable");
        HiddenLifetime = lifetime;

        async Task CheckRealtimeWrite()
        {
            var item = Service.Repository.UpsertText("realtime without panel", null);
            var asset = Service.Repository.ActiveLanAsset(item.ContentId)!;
            var count = Service.Repository.Search().Count;
            await Task.Run(() => network.WriteRequested!(asset, () => true));
            Require(Window is null && clipboard.WrittenText == item.Text, "Realtime write depended on panel dispatcher");
            clipboard.WrittenText = "not overwritten";
            await Task.Run(() => network.WriteRequested!(asset, () => false));
            Require(clipboard.WrittenText == "not overwritten", "Expired realtime request was written");
            await Service.CaptureAsync();
            Require(Service.Repository.Search().Count == count, "Realtime write echoed into history");
        }
        async Task CheckBackgroundTransfer()
        {
            using var remote = new Clip.Lan.DeviceIdentity(Clip.Lan.Protocol.Id(), "Lifecycle peer",
                System.Security.Cryptography.ECDsa.Create(System.Security.Cryptography.ECCurve.NamedCurves.nistP256));
            Service.Repository.SavePeer(new(remote.Hello, null));
            using var connection = new Clip.Lan.FileTransferConnection(remote,
                new(network.Identity.Hello, $"https://127.0.0.1:{network.Identity.Hello.ListenPort}/"));
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            var file = new Clip.Lan.FileInvite(Clip.Lan.Protocol.Id(), "background.txt", 4);
            await connection.Call<Clip.Lan.FileTransferInfo>("offer", file, timeout.Token);
            while (TrayInvite != file.Id) await Task.Delay(20, timeout.Token);
            Require(Window is null, "Incoming transfer created UI");
            Native.PostMessage(Host.MessageHwnd, Native.ActivateMessage, 0, 0);
            while (Window is null) await Task.Delay(20, timeout.Token);
            Require(Window.AppWindow.IsVisible, "Activation message did not reopen panel");
            await Window.DestroyAsync();
            Window = null;
            var directory = Directory.CreateDirectory(Path.Combine(HistoryRepository.DataDirectory, "received"));
            await network.Files.Decide(network.Files.Rows.Single(x => x.File.Id == file.Id), "accept", directory.FullName);
            Require(network.Files.Rows.Single(x => x.File.Id == file.Id).State == "accepted", "Transfer decision failed without UI");
            await connection.Call<Clip.Lan.FileTransferInfo>("cancel", file.Id, timeout.Token);
        }

        async Task CheckBackgroundCapture(string phase)
        {
            clipboard.Publish("Lifecycle capture " + phase);
            await Service.CaptureAsync();
            Require(Service.Repository.Search("Lifecycle capture " + phase).Count == 1 && Window is null, "Background text capture failed");
            using var bitmap = new Windows.Graphics.Imaging.SoftwareBitmap(Windows.Graphics.Imaging.BitmapPixelFormat.Bgra8, 32, 16,
                Windows.Graphics.Imaging.BitmapAlphaMode.Premultiplied);
            clipboard.Publish(null, await ImageStore.EncodeAsync(bitmap, Windows.Graphics.Imaging.BitmapEncoder.PngEncoderId));
            await Service.CaptureAsync();
            Require(Service.Repository.Search(kind: "image").Count > 0 && Window is null, "Background image capture failed");
            var path = Path.Combine(HistoryRepository.DataDirectory, "capture-" + phase + ".txt");
            await File.WriteAllTextAsync(path, "file capture");
            clipboard.Publish(null, files: [path]);
            await Service.CaptureAsync();
            Require(Service.Repository.Search(kind: "files").Any(x => x.Text == path) && Window is null, "Background file capture failed");
            await Service.SaveSettingsAsync(Service.Settings with { Paused = true });
            clipboard.Publish("Paused " + phase);
            await Service.CaptureAsync();
            Require(Service.Repository.Search("Paused " + phase).Count == 0, "Pause failed without UI");
            await Service.SaveSettingsAsync(Service.Settings with { Paused = false });
        }
        async Task CheckBackgroundQueue()
        {
            await Service.ChangeQueueAsync(r => r.ClearQueue());
            var item = Service.Repository.UpsertText("background paste", null);
            await Service.ChangeQueueAsync(r => r.AddToQueue([item.Id, item.Id]));
            await PasteQueueNextAsync();
            Require(Window is null && clipboard.WrittenText == item.Text && Service.Repository.GetQueueState().Cursor == 1,
                "Successful queue paste created UI or lost cursor");
            await ChangeQueueAsync(r => r.BackQueue());
            Require(Window is null && Service.Repository.GetQueueState().Cursor == 0, "Background queue back failed");
            clipboard.PasteSucceeds = false;
            await PasteQueueNextAsync();
            Require(Window is not null && Service.Repository.GetQueueState().Cursor == 0, "Failed paste did not show UI or advanced cursor");
            clipboard.PasteSucceeds = true;
            await Window!.DestroyAsync();
            Window = null;
            await Service.SaveSettingsAsync(Service.Settings with { QueueCollectionMode = "Automatic" });
            clipboard.Publish("automatic queue capture");
            await Service.CaptureAsync();
            Require(Window is null && Service.Repository.GetQueueRows().Any(x => x.Title == "automatic queue capture"), "Automatic queue capture failed without UI");
            await Service.SaveSettingsAsync(Service.Settings with { QueueCollectionMode = "Manual" });
        }

        async Task OpenAndHide(int cycle)
        {
            ShowPanel();
            var panel = Window!;
            references.Add(new(panel));
            await Task.Delay(100);
            controls.AddRange(await panel.ExerciseLifecycleUiAsync());
            if (cycle == 2) { await panel.CheckDeferredDialogReleaseAsync(); ShowPanel(); }
            if (cycle == 3) { await panel.CheckDeferredSaveReleaseAsync(); ShowPanel(); }
            Sample("visible", cycle);
            HidePanel();
            ShowPanel();
            Require(ReferenceEquals(panel, Window), "Panel was not reused before timeout");
            HidePanel();
        }
        void Sample(string phase, int cycle)
        {
            using var process = Process.GetCurrentProcess();
            samples.Add(new { Phase = phase, Cycle = cycle, process.PrivateMemorySize64, process.WorkingSet64,
                process.HandleCount, ManagedBytes = GC.GetTotalMemory(false) });
        }
        static void Require(bool condition, string message)
        {
            if (!condition) throw new InvalidOperationException(message);
        }
    }
}
