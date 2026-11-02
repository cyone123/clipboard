using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Text;

namespace Clip;

internal sealed class ClipboardAccess(nint hwnd) : IClipboardCapture, IClipboardWriter
{
    private readonly uint marker = RegisterClipboardFormat("Clip.Desktop.OwnWrite");
    private readonly string token = Guid.NewGuid().ToString("N");
    private uint ownSequence;
    private long ownWrittenAt;
    internal static uint Sequence => GetClipboardSequenceNumber();
    public ClipboardPayload? Read()
    {
        if (!OpenClipboard(hwnd)) throw new Win32Exception(Marshal.GetLastWin32Error());
        try
        {
            var seq = Sequence;
            var stamp = ReadBytes(marker, 256);
            if (seq == ownSequence && Environment.TickCount64-ownWrittenAt < 5000 && stamp is not null && Encoding.Unicode.GetString(stamp).TrimEnd('\0') == token) return null;
            var data = ReadBytes(13, 16 * 1024 * 1024);
            return data is null ? null : new ClipboardPayload(seq, Encoding.Unicode.GetString(data).Split('\0')[0]);
        }
        finally { CloseClipboard(); }
    }
    public void WriteText(string text)
    {
        if (!OpenClipboard(hwnd)) throw new Win32Exception(Marshal.GetLastWin32Error());
        try
        {
            if (!EmptyClipboard()) throw new Win32Exception();
            Put(13, Encoding.Unicode.GetBytes(text + '\0')); Put(marker, Encoding.Unicode.GetBytes(token + '\0'));
            ownSequence = Sequence; ownWrittenAt = Environment.TickCount64;
        }
        finally { CloseClipboard(); }
    }
    private static byte[]? ReadBytes(uint format, int limit)
    {
        var handle = GetClipboardData(format); if (handle == 0) return null;
        var size = GlobalSize(handle); if (size == 0 || size > (nuint)limit) return null;
        var pointer = GlobalLock(handle); if (pointer == 0) return null;
        try { var bytes = new byte[(int)size]; Marshal.Copy(pointer, bytes, 0, bytes.Length); return bytes; }
        finally { GlobalUnlock(handle); }
    }
    private static void Put(uint format, byte[] bytes)
    {
        var handle = GlobalAlloc(0x42, (nuint)bytes.Length); if (handle == 0) throw new OutOfMemoryException();
        var pointer = GlobalLock(handle);
        if (pointer == 0) { GlobalFree(handle); throw new Win32Exception(); }
        try { Marshal.Copy(bytes,0,pointer,bytes.Length); } finally { GlobalUnlock(handle); }
        if (SetClipboardData(format,handle) == 0) { GlobalFree(handle); throw new Win32Exception(); }
    }
    [DllImport("user32.dll", SetLastError = true)] private static extern bool OpenClipboard(nint hwnd);
    [DllImport("user32.dll")] private static extern bool CloseClipboard();
    [DllImport("user32.dll")] private static extern bool EmptyClipboard();
    [DllImport("user32.dll")] private static extern nint GetClipboardData(uint format);
    [DllImport("user32.dll")] private static extern nint SetClipboardData(uint format, nint memory);
    [DllImport("user32.dll", CharSet=CharSet.Unicode)] internal static extern uint RegisterClipboardFormat(string name);
    [DllImport("user32.dll")] private static extern uint GetClipboardSequenceNumber();
    [DllImport("kernel32.dll")] private static extern nuint GlobalSize(nint memory);
    [DllImport("kernel32.dll")] private static extern nint GlobalLock(nint memory);
    [DllImport("kernel32.dll")] private static extern bool GlobalUnlock(nint memory);
    [DllImport("kernel32.dll")] private static extern nint GlobalAlloc(uint flags,nuint size);
    [DllImport("kernel32.dll")] private static extern nint GlobalFree(nint memory);
}
