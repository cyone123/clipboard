using System.Runtime.InteropServices;
using Microsoft.UI.Xaml;

namespace Clip;

internal sealed class Native : IDisposable
{
    private const int TrayMessage = 0x8001;
    private readonly MainWindow window;
    private readonly WndProc callback;
    private readonly nint previous;
    internal readonly nint Hwnd;
    internal nint Target;
    internal event Action? ClipboardChanged;
    internal bool HotkeyRegistered { get; private set; }
    private int hotkeyId=1;
    private uint boundModifiers=3,boundKey=0x56;
    internal static readonly uint ActivateMessage = RegisterWindowMessage("Clip.Desktop.Activate");

    internal Native(MainWindow window)
    {
        this.window = window;
        Hwnd = WinRT.Interop.WindowNative.GetWindowHandle(window);
        callback = Procedure;
        previous = SetWindowLongPtr(Hwnd, -4, Marshal.GetFunctionPointerForDelegate(callback));
        AddClipboardFormatListener(Hwnd);
        HotkeyRegistered = RegisterHotKey(Hwnd, 1, 0x4003, 0x56);
        var data = TrayData();
        Shell_NotifyIcon(0, ref data);
    }
    private NotifyIcon TrayData() => new() { Size = (uint)Marshal.SizeOf<NotifyIcon>(), Hwnd = Hwnd, Id = 1, Flags = 7,
        Message = TrayMessage, Icon = LoadIcon(0, (nint)32512), Tip = "Clip · 剪贴板历史" };
    internal static void SignalExisting() => PostMessage((nint)0xffff, ActivateMessage, 0, 0);
    internal void RememberTarget() { var active = GetForegroundWindow(); GetWindowThreadProcessId(active,out var pid); if (active != 0 && pid != Environment.ProcessId) Target = active; }
    internal bool RestoreTarget() => Target != 0 && IsWindow(Target) && SetForegroundWindow(Target);
    internal bool Rebind(uint modifiers, uint key)
    {
        if(HotkeyRegistered && modifiers==boundModifiers && key==boundKey)return true;
        var next=hotkeyId==1?2:1;
        if(!RegisterHotKey(Hwnd,next,modifiers|0x4000,key))return false;
        UnregisterHotKey(Hwnd,hotkeyId);hotkeyId=next;boundModifiers=modifiers;boundKey=key;HotkeyRegistered=true;return true;
    }
    private nint Procedure(nint hwnd, uint message, nuint wparam, nint lparam)
    {
        if (message == 0x312 || message == ActivateMessage) { RememberTarget(); window.Toggle(); return 0; }
        if (message == 0x31d) ClipboardChanged?.Invoke();
        if (message == TrayMessage)
        {
            if ((int)lparam == 0x202) { RememberTarget(); window.Toggle(); }
            if ((int)lparam == 0x205)
            {
                RememberTarget();
                var menu = CreatePopupMenu();
                AppendMenu(menu, 0, 1, "打开历史"); AppendMenu(menu, 0, 2, "设置"); AppendMenu(menu, 0, 3, "退出 Clip");
                AppendMenu(menu,0,4,window.CapturePaused?"恢复捕获":"暂停捕获");
                GetCursorPos(out var point); SetForegroundWindow(Hwnd);
                var choice = TrackPopupMenu(menu, 0x100, point.X, point.Y, 0, Hwnd, 0);
                DestroyMenu(menu);
                if (choice == 1) { window.ShowPanel(); }
                if (choice == 2) { window.ShowPanel(); window.Settings_Click(this, new RoutedEventArgs()); }
                if (choice == 3) window.Quit();
                if (choice == 4) window.ToggleCapture();
            }
        }
        return CallWindowProc(previous, hwnd, message, wparam, lparam);
    }
    internal static (string? Name,string? Path) ClipboardSource()
    {
        var owner=GetClipboardOwner();if(owner==0)owner=GetForegroundWindow();
        GetWindowThreadProcessId(owner,out var pid);
        try
        {
            using var process=System.Diagnostics.Process.GetProcessById((int)pid);
            string? path=null;try{path=process.MainModule?.FileName;}catch{ }
            return(process.ProcessName,path);
        }
        catch{return(null,null);}
    }
    [DllImport("user32.dll")] private static extern nint GetClipboardOwner();
    internal static async Task<bool> RequestPasteAsync(nint target)
    {
        for (var i=0;i<30;i++)
        {
            if ((GetAsyncKeyState(0x11)&0x8000)==0 && (GetAsyncKeyState(0x12)&0x8000)==0 && (GetAsyncKeyState(0x10)&0x8000)==0) break;
            if (i==29) return false;
            await Task.Delay(20);
        }
        if (GetForegroundWindow()!=target) return false;
        var input = new[] { Key(0x11,0),Key(0x56,0),Key(0x56,2),Key(0x11,2) };
        return SendInput(4,input,Marshal.SizeOf<Input>())==4;
    }
    private static Input Key(ushort key,uint flags) => new() {Type=1,KeyCode=key,Flags=flags};
    [StructLayout(LayoutKind.Explicit,Size=40)] private struct Input
    {
        [FieldOffset(0)] public uint Type;
        [FieldOffset(8)] public ushort KeyCode;
        [FieldOffset(10)] public ushort Scan;
        [FieldOffset(12)] public uint Flags;
        [FieldOffset(16)] public uint Time;
        [FieldOffset(24)] public nuint Extra;
    }
    [DllImport("user32.dll")] private static extern uint SendInput(uint count,Input[] inputs,int size);
    [DllImport("user32.dll")] private static extern short GetAsyncKeyState(int key);
    [DllImport("user32.dll")] internal static extern uint GetWindowThreadProcessId(nint hwnd,out uint pid);
    public void Dispose() { var data = TrayData(); Shell_NotifyIcon(2, ref data); RemoveClipboardFormatListener(Hwnd); UnregisterHotKey(Hwnd, 1); UnregisterHotKey(Hwnd,2); SetWindowLongPtr(Hwnd, -4, previous); }

    private delegate nint WndProc(nint hwnd, uint msg, nuint wparam, nint lparam);
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)] private struct NotifyIcon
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
    [DllImport("user32.dll", EntryPoint = "SetWindowLongPtrW")] private static extern nint SetWindowLongPtr(nint h, int i, nint value);
    [DllImport("user32.dll")] private static extern nint CallWindowProc(nint p, nint h, uint m, nuint w, nint l);
    [DllImport("user32.dll")] private static extern bool AddClipboardFormatListener(nint h);
    [DllImport("user32.dll")] private static extern bool RemoveClipboardFormatListener(nint h);
    [DllImport("user32.dll")] private static extern bool RegisterHotKey(nint h, int id, uint modifiers, uint key);
    [DllImport("user32.dll")] private static extern bool UnregisterHotKey(nint h, int id);
    [DllImport("user32.dll")] internal static extern nint GetForegroundWindow();
    [DllImport("user32.dll")] internal static extern bool SetForegroundWindow(nint h);
    [DllImport("user32.dll")] internal static extern bool IsWindow(nint h);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern uint RegisterWindowMessage(string name);
    [DllImport("user32.dll")] private static extern bool PostMessage(nint h, uint m, nuint w, nint l);
    [DllImport("shell32.dll", CharSet = CharSet.Unicode)] private static extern bool Shell_NotifyIcon(uint command, ref NotifyIcon data);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern nint LoadIcon(nint instance, nint name);
    [DllImport("user32.dll")] private static extern nint CreatePopupMenu();
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern bool AppendMenu(nint menu, uint flags, nuint id, string text);
    [DllImport("user32.dll")] private static extern int TrackPopupMenu(nint menu, uint flags, int x, int y, int reserved, nint hwnd, nint rect);
    [DllImport("user32.dll")] private static extern bool DestroyMenu(nint menu);
    [DllImport("user32.dll")] private static extern bool GetCursorPos(out Point point);
}
