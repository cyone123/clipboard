using System.Runtime.InteropServices;
using Microsoft.UI.Xaml;

namespace Clip;

internal sealed class Native : IDisposable
{
    private const int TrayMessage = 0x8001;
    private readonly DesktopRuntime runtime;
    private readonly bool uiOnly;
    private nint panel;
    private nint panelPrevious;
    private readonly WndProc panelCallback;
    private readonly WndProc callback;
    private readonly nint previous;
    internal readonly nint MessageHwnd;
    internal nint Hwnd => panel != 0 ? panel : MessageHwnd;
    internal nint Target;
    private uint targetProcess;
    internal double Scale => GetDpiForWindow(Hwnd) / 96d;
    internal bool IsPanelForeground => panel != 0 && GetForegroundWindow() == panel || runtime.RemoteHwnd != 0 && GetForegroundWindow() == runtime.RemoteHwnd;
    internal bool IsForegroundInApp
    {
        get { GetWindowThreadProcessId(GetForegroundWindow(), out var pid); return pid == Environment.ProcessId || pid == runtime.OtherProcessId; }
    }
    internal void BringPanelToFront()
    {
        // Topmost only while the popup is visible; foreground activation is a separate request.
        SetWindowPos(Hwnd, (nint)(-1), 0, 0, 0, 0, 0x43);
        SetForegroundWindow(Hwnd);
        if(runtime.OtherProcessId!=0) AllowSetForegroundWindow((uint)runtime.OtherProcessId);
    }
    internal void ReleaseTopmost() => SetWindowPos(Hwnd, (nint)(-2), 0, 0, 0, 0, 0x13);
    internal event Action? ClipboardChanged;
    internal event Action? AppearanceChanged;
    internal bool HotkeyRegistered => boundKeys.ContainsKey(1);
    internal char CurrentHotkeyLetter => (char)boundKeys.GetValueOrDefault(1, 0x56u);
    internal bool ClipboardListening { get; }
    private readonly Dictionary<int, uint> boundKeys = new();
    private readonly nint trayIcon;
    private readonly uint taskbarCreated = RegisterWindowMessage("TaskbarCreated");
    private static uint HotkeyModifiers => App.IsSmokeTest ? 0x400fu : 0x4003u;
    internal static readonly uint ActivateMessage = RegisterWindowMessage("Clip.Desktop.Activate");
    internal static readonly uint UiNavigateMessage = RegisterWindowMessage("Clip.Desktop.UiNavigate");

    internal Native(DesktopRuntime runtime, bool uiOnly=false)
    {
        this.runtime = runtime;
        this.uiOnly=uiOnly;
        callback = Procedure;
        panelCallback = PanelProcedure;
        MessageHwnd = CreateWindowEx(0x80, "STATIC", uiOnly ? "Clip.UI" : App.IsSmokeTest ? $"Clip.Background.Test.{Environment.ProcessId}" : "Clip.Background", unchecked((int)0x80000000),
            0, 0, 0, 0, 0, 0, 0, 0);
        if (MessageHwnd == 0) throw new System.ComponentModel.Win32Exception();
        previous = SetWindowLongPtr(MessageHwnd, -4, Marshal.GetFunctionPointerForDelegate(callback));
        if(uiOnly) return;
        ClipboardListening = AddClipboardFormatListener(MessageHwnd);
        if (!ClipboardListening) throw new System.ComponentModel.Win32Exception();
        var defaults = new AppSettings().HotkeyLetters;
        for (var i = 0; i < defaults.Length; i++)
            if (RegisterHotKey(MessageHwnd, i + 1, HotkeyModifiers, defaults[i][0])) boundKeys[i + 1] = defaults[i][0];
        trayIcon = LoadImage(0, Path.Combine(AppContext.BaseDirectory, "Assets", "Clip.ico"), 1, 32, 32, 0x10);
        var data = TrayData();
        Shell_NotifyIcon(0, ref data);
    }
    private NotifyIcon TrayData() => new()
    {
        Size = (uint)Marshal.SizeOf<NotifyIcon>(),
        Hwnd = MessageHwnd,
        Id = 1,
        Flags = 7,
        Message = TrayMessage,
        Icon = trayIcon != 0 ? trayIcon : LoadIcon(0, (nint)32512),
        Tip = runtime.CapturePaused ? "Clip · 捕获已暂停" : runtime.QueueCollecting ? "Clip · 正在收集队列" : "Clip · 正在捕获"
    };
    internal static void SignalExisting()
    {
        var target=FindWindow("Static","Clip.Background");
        if(target==0) return;
        GetWindowThreadProcessId(target,out var pid);
        AllowSetForegroundWindow(pid);
        PostMessage(target,ActivateMessage,0,0);
    }
    [DllImport("user32.dll", CharSet=CharSet.Unicode)] private static extern nint FindWindow(string className,string title);
    internal static void ShowStartupError() => MessageBox(0, "Clip 启动失败，请检查应用文件是否完整以及数据目录是否可写。诊断日志位于 %LOCALAPPDATA%\\Clip。", "Clip", 0x10);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern int MessageBox(nint hwnd, string text, string title, uint type);
    internal void RememberTarget() { var active = GetForegroundWindow(); GetWindowThreadProcessId(active, out var pid); if (active != 0 && pid != Environment.ProcessId && pid != runtime.OtherProcessId) { Target = active; targetProcess = pid; } }
    internal void SetTarget(nint target) { Target=target; GetWindowThreadProcessId(target,out targetProcess); }
    internal bool RestoreTarget()
    {
        if (Target == 0 || !IsWindow(Target)) return false;
        GetWindowThreadProcessId(Target, out var pid);
        return pid == targetProcess && SetForegroundWindow(Target);
    }
    internal bool ConfigureHotkeys(AppSettings settings)
    {
        if(runtime.IsUiProcess) return true;
        var letters = settings.HotkeyLetters;
        if (letters.Distinct().Count() != letters.Length) return false;
        if (boundKeys.Count == 4 && letters.Select((letter, i) => boundKeys.GetValueOrDefault(i + 1) == letter[0]).All(v => v)) return true;
        var previousKeys = boundKeys.ToArray();
        foreach (var id in boundKeys.Keys) UnregisterHotKey(MessageHwnd, id);
        boundKeys.Clear();
        for (var i = 0; i < letters.Length; i++)
        {
            if (RegisterHotKey(MessageHwnd, i + 1, HotkeyModifiers, letters[i][0])) { boundKeys[i + 1] = letters[i][0]; continue; }
            foreach (var id in boundKeys.Keys) UnregisterHotKey(MessageHwnd, id);
            boundKeys.Clear();
            foreach (var (id, key) in previousKeys) if (RegisterHotKey(MessageHwnd, id, HotkeyModifiers, key)) boundKeys[id] = key;
            return false;
        }
        return true;
    }
    internal string HotkeyStatus => string.Join("；", new[] { "打开面板", "队列收集", "队列下一项", "队列回退" }
        .Select((name, i) => boundKeys.TryGetValue(i + 1, out var key) ? $"{name}：Ctrl+Alt+{(char)key}" : $"{name}：未注册"));
    private nint Procedure(nint hwnd, uint message, nuint wparam, nint lparam)
    {
        if (!uiOnly && message == ActivateMessage) { RememberTarget(); runtime.ShowPanel(); return 0; }
        if (message == 0x312)
        {
            RememberTarget();
            switch ((int)wparam)
            {
                case 1: runtime.Toggle(); break;
                case 2: runtime.ToggleQueueCollection(); break;
                case 3: runtime.PasteQueueNext(); break;
                case 4: runtime.BackQueue(); break;
            }
            return 0;
        }
        if (message == 0x31d) ClipboardChanged?.Invoke();
        if (message is 0x1a or 0x31a) AppearanceChanged?.Invoke();
        if (!uiOnly && message == taskbarCreated) { var data = TrayData(); Shell_NotifyIcon(0, ref data); }
        if (!uiOnly && message == TrayMessage)
        {
            if ((int)lparam == 0x405) runtime.OpenTransferPanel(fromNotice: true);
            if ((int)lparam == 0x202) { RememberTarget(); runtime.Toggle(); }
            if ((int)lparam == 0x205)
            {
                RememberTarget();
                var menu = CreatePopupMenu();
                AppendMenu(menu, 0, 1, "打开历史");
                AppendMenu(menu, 0, 4, runtime.CapturePaused ? "恢复捕获" : "暂停捕获");
                AppendMenu(menu, 0, 5, runtime.QueueCollecting ? "结束队列收集" : "开始队列收集");
                AppendMenu(menu, 0, 6, "粘贴队列下一项");
                AppendMenu(menu, 0, 7, "回退队列一项");
                AppendMenu(menu, 0, 2, "设置");
                AppendMenu(menu, 0, 8, "传输");
                AppendMenu(menu, 0, 3, "退出 Clip");
                GetCursorPos(out var point); SetForegroundWindow(MessageHwnd);
                var choice = TrackPopupMenu(menu, 0x100, point.X, point.Y, 0, MessageHwnd, 0);
                DestroyMenu(menu);
                if (choice == 1) { runtime.ShowPanel(); }
                if (choice == 2) runtime.OpenSettings();
                if (choice == 8) runtime.OpenTransferPanel();
                if (choice == 3) runtime.Quit();
                if (choice == 4) runtime.ToggleCapture();
                if (choice == 5) runtime.ToggleQueueCollection();
                if (choice == 6) runtime.PasteQueueNext();
                if (choice == 7) runtime.BackQueue();
            }
        }
        return CallWindowProc(previous, hwnd, message, wparam, lparam);
    }
    internal void AttachPanel(nint hwnd)
    {
        panel = hwnd;
        panelPrevious = SetWindowLongPtr(panel, -4, Marshal.GetFunctionPointerForDelegate(panelCallback));
    }
    internal void DetachPanel()
    {
        if (panel == 0) return;
        SetWindowLongPtr(panel, -4, panelPrevious);
        panel = 0;
    }
    private nint PanelProcedure(nint hwnd, uint message, nuint wparam, nint lparam)
    {
        if(uiOnly && message==UiNavigateMessage) { runtime.RequestUiRefresh(); return 0; }
        var result = CallWindowProc(panelPrevious, hwnd, message, wparam, lparam);
        if (message == 0x24)
        {
            var info = Marshal.PtrToStructure<MinMaxInfo>(lparam);
            info.MinTrackSize = new Point { X = (int)(440 * Scale), Y = (int)(480 * Scale) };
            Marshal.StructureToPtr(info, lparam, false);
        }
        return result;
    }
    [DllImport("user32.dll", EntryPoint = "CreateWindowExW", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern nint CreateWindowEx(uint extended, string className, string name, int style,
        int x, int y, int width, int height, nint parent, nint menu, nint instance, nint parameter);
    [DllImport("user32.dll")] private static extern bool DestroyWindow(nint hwnd);
    internal static (string? Name, string? Path) ClipboardSource()
    {
        var owner = GetClipboardOwner(); if (owner == 0) owner = GetForegroundWindow();
        GetWindowThreadProcessId(owner, out var pid);
        try
        {
            using var process = System.Diagnostics.Process.GetProcessById((int)pid);
            string? path = null; try { path = process.MainModule?.FileName; } catch { }
            return (process.ProcessName, path);
        }
        catch { return (null, null); }
    }
    [DllImport("user32.dll")] private static extern nint GetClipboardOwner();
    internal static Task<bool> RequestPasteAsync(nint target)
    {
        if (target == 0 || GetForegroundWindow() != target) return Task.FromResult(false);
        var held = PasteInput.HeldModifiers(key => (GetAsyncKeyState(key) & 0x8000) != 0);
        var input = PasteInput.Create(held);
        // Recheck immediately before injecting; never redirect paste to a newly focused runtime.
        if (GetForegroundWindow() != target) return Task.FromResult(false);
        var sent = SendInput((uint)input.Length, input, Marshal.SizeOf<PasteInput.Input>());
        if (sent > 0 && sent < input.Length)
        {
            var recovery = PasteInput.Recover(held);
            SendInput((uint)recovery.Length, recovery, Marshal.SizeOf<PasteInput.Input>());
        }
        return Task.FromResult(sent == input.Length);
    }
    [DllImport("user32.dll")] private static extern uint SendInput(uint count, PasteInput.Input[] inputs, int size);
    [DllImport("user32.dll")] private static extern short GetAsyncKeyState(int key);
    internal static bool SelectionModifierDown => (GetAsyncKeyState(0x11) & 0x8000) != 0 || (GetAsyncKeyState(0x10) & 0x8000) != 0;
    [DllImport("user32.dll")] internal static extern uint GetWindowThreadProcessId(nint hwnd, out uint pid);
    internal void UpdateTray() { if(runtime.IsUiProcess) return; var data = TrayData(); Shell_NotifyIcon(1, ref data); }
    internal void NotifyFileInvite()
    {
        var data = TrayData();
        data.Flags = 0x10;
        data.Info = "收到一个文件邀请";
        data.Title = "Clip";
        data.InfoFlags = 1;
        Shell_NotifyIcon(1, ref data);
    }
    public void Dispose() { var data = TrayData(); Shell_NotifyIcon(2, ref data); RemoveClipboardFormatListener(MessageHwnd); foreach (var id in boundKeys.Keys) UnregisterHotKey(MessageHwnd, id); boundKeys.Clear(); SetWindowLongPtr(MessageHwnd, -4, previous); DestroyWindow(MessageHwnd); if (trayIcon != 0) DestroyIcon(trayIcon); }

    private delegate nint WndProc(nint hwnd, uint msg, nuint wparam, nint lparam);
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct NotifyIcon
    {
        public uint Size; public nint Hwnd; public uint Id, Flags, Message; public nint Icon;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string Tip;
        public uint State, StateMask;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 256)] public string Info;
        public uint Version;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 64)] public string Title;
        public uint InfoFlags; public Guid Guid; public nint BalloonIcon;
    }
    [StructLayout(LayoutKind.Sequential)] internal struct Point { public int X, Y; }
    [StructLayout(LayoutKind.Sequential)] private struct MinMaxInfo { public Point Reserved, MaxSize, MaxPosition, MinTrackSize, MaxTrackSize; }
    [DllImport("user32.dll")] private static extern uint GetDpiForWindow(nint hwnd);
    [DllImport("user32.dll", EntryPoint = "SetWindowLongPtrW")] private static extern nint SetWindowLongPtr(nint h, int i, nint value);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern nint CallWindowProc(nint p, nint h, uint m, nuint w, nint l);
    [DllImport("user32.dll")] private static extern bool AddClipboardFormatListener(nint h);
    [DllImport("user32.dll")] private static extern bool RemoveClipboardFormatListener(nint h);
    [DllImport("user32.dll")] private static extern bool RegisterHotKey(nint h, int id, uint modifiers, uint key);
    [DllImport("user32.dll")] private static extern bool UnregisterHotKey(nint h, int id);
    [DllImport("user32.dll")] internal static extern nint GetForegroundWindow();
    [DllImport("user32.dll")] internal static extern bool AllowSetForegroundWindow(uint processId);
    [DllImport("user32.dll")] internal static extern bool SetForegroundWindow(nint h);
    [DllImport("user32.dll")] private static extern bool SetWindowPos(nint hwnd, nint after, int x, int y, int width, int height, uint flags);
    [DllImport("user32.dll")] internal static extern bool IsWindow(nint h);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern uint RegisterWindowMessage(string name);
    [DllImport("user32.dll")] internal static extern bool PostMessage(nint h, uint m, nuint w, nint l);
    [DllImport("shell32.dll", CharSet = CharSet.Unicode)] private static extern bool Shell_NotifyIcon(uint command, ref NotifyIcon data);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern nint LoadIcon(nint instance, nint name);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern nint LoadImage(nint instance, string name, uint type, int width, int height, uint flags);
    [DllImport("user32.dll")] private static extern bool DestroyIcon(nint icon);
    [DllImport("user32.dll")] private static extern nint CreatePopupMenu();
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern bool AppendMenu(nint menu, uint flags, nuint id, string text);
    [DllImport("user32.dll")] private static extern int TrackPopupMenu(nint menu, uint flags, int x, int y, int reserved, nint hwnd, nint rect);
    [DllImport("user32.dll")] private static extern bool DestroyMenu(nint menu);
    [DllImport("user32.dll")] private static extern bool GetCursorPos(out Point point);
}
