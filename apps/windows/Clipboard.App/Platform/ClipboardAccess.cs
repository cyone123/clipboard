using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Text;

namespace Clip;

internal sealed class ClipboardAccess(nint hwnd, Func<(string? Name, string? Path)> getSource) : IClipboardCapture, IClipboardWriter
{
    private readonly uint marker = RegisterClipboardFormat("Clip.Desktop.OwnWrite");
    private readonly uint dropEffect = RegisterClipboardFormat("Preferred DropEffect");
    private const uint FileDropFormat = 15;
    private const int MaxFileDropBytes = 16 * 1024 * 1024;
    private readonly string token = Guid.NewGuid().ToString("N");
    private uint ownSequence;
    public int MaxImageBytes { get; set; } = ImageStore.MaxBytes;
    internal static uint Sequence => GetClipboardSequenceNumber();
    public uint CurrentSequence => Sequence;
    public ClipboardPayload? Read(int maxPayloadBytes, bool captureFiles = false)
    {
        if (!OpenClipboard(hwnd)) throw new Win32Exception(Marshal.GetLastWin32Error());
        try
        {
            // CloseClipboard and Windows format synthesis may advance the sequence
            // after SetClipboardData. Our own HWND remains the clipboard owner, so
            // don't require an exact pre-close sequence match for these notifications.
            if (GetClipboardOwner() == hwnd) return null;
            var seq = Sequence;
            var stamp = ReadBytes(marker, 256);
            if (seq == ownSequence && stamp is not null && Encoding.Unicode.GetString(stamp).TrimEnd('\0') == token) return null;
            var source = getSource();
            ClipboardPayload Payload(string? text, byte[]? image = null, string? format = null) => new(seq, text, image, format, source.Name, source.Path);
            if (captureFiles && GetClipboardData(FileDropFormat) is var drop && drop != 0)
            {
                var effect = ReadBytes(dropEffect, 4);
                if (effect?.Length == 4 && (BitConverter.ToUInt32(effect) & 3) == 2) return null;
                var paths = ReadFilePaths(drop, maxPayloadBytes);
                if (paths is not null) return Payload(null) with { FilePaths = paths };
            }
            foreach (var name in new[] { "PNG", "image/png", "JFIF", "JPEG", "image/jpeg", "WebP", "image/webp" })
            {
                var image = ReadBytes(RegisterClipboardFormat(name), MaxImageBytes, maxPayloadBytes);
                if (image is not null) return Payload(null, image, name);
            }
            var dib = ReadBytes(17, 160 * 1024 * 1024, maxPayloadBytes) ?? ReadBytes(8, 160 * 1024 * 1024, maxPayloadBytes);
            if (dib is not null) return Payload(null, dib, "DIB");
            var bitmap = GetClipboardData(2);
            if (bitmap != 0) return Payload(null, BitmapAsDib(bitmap, maxPayloadBytes), "CF_BITMAP");
            var data = ReadBytes(13, 16 * 1024 * 1024, maxPayloadBytes);
            if (data is null) return null;
            var length = 0;
            while (length + 1 < data.Length && (data[length] != 0 || data[length + 1] != 0)) length += 2;
            return Payload(Encoding.Unicode.GetString(data, 0, length));
        }
        finally { CloseClipboard(); }
    }
    internal void WriteImage(byte[] png, byte[] dib, string? filePath = null)
    {
        if (!OpenClipboard(hwnd)) throw new Win32Exception(Marshal.GetLastWin32Error());
        try
        {
            if (!EmptyClipboard()) throw new Win32Exception();
            Put(RegisterClipboardFormat("PNG"), png); Put(17, dib);
            if (filePath is not null)
            {
                Put(FileDropFormat, DropFiles([filePath]));
                Put(dropEffect, BitConverter.GetBytes(1)); // DROPEFFECT_COPY
            }
            Put(marker, Encoding.Unicode.GetBytes(token + '\0'));
            ownSequence = Sequence;
        }
        finally { CloseClipboard(); }
    }
    private static string[]? ReadFilePaths(nint drop, int maxPayloadBytes)
    {
        if (GlobalSize(drop) > MaxFileDropBytes) throw new CaptureQueueFullException();
        var count = DragQueryFile(drop, uint.MaxValue, null, 0);
        if (count == 0) return null;
        long budget = maxPayloadBytes;
        var paths = new List<string>();
        for (uint index = 0; index < count; index++)
        {
            var length = DragQueryFile(drop, index, null, 0);
            budget -= (length + 1L) * sizeof(char);
            if (budget < 0) throw new CaptureQueueFullException();
            var path = new StringBuilder(checked((int)length + 1));
            if (length == 0 || DragQueryFile(drop, index, path, (uint)path.Capacity) != length) return null;
            var value = path.ToString();
            if (!Path.IsPathFullyQualified(value) || value.Contains('\r') || value.Contains('\n')) return null;
            paths.Add(value);
        }
        return paths.ToArray();
    }
    internal void WriteFiles(IReadOnlyList<string> paths)
    {
        var drop = DropFiles(paths);
        if (!OpenClipboard(hwnd)) throw new Win32Exception(Marshal.GetLastWin32Error());
        try
        {
            if (!EmptyClipboard()) throw new Win32Exception();
            Put(FileDropFormat, drop);
            Put(dropEffect, BitConverter.GetBytes(1)); // DROPEFFECT_COPY
            Put(marker, Encoding.Unicode.GetBytes(token + '\0'));
            ownSequence = Sequence;
        }
        finally { CloseClipboard(); }
    }
    private static byte[] DropFiles(IReadOnlyList<string> filePaths)
    {
        const int headerSize = 20; // DROPFILES uses DWORD, POINT, BOOL, BOOL.
        var paths = Encoding.Unicode.GetBytes(string.Join('\0', filePaths) + "\0\0");
        var result = new byte[headerSize + paths.Length];
        BitConverter.GetBytes(headerSize).CopyTo(result, 0);
        BitConverter.GetBytes(1).CopyTo(result, 16); // fWide
        paths.CopyTo(result, headerSize);
        return result;
    }
    private static byte[] BitmapAsDib(nint bitmap, int maxPayloadBytes)
    {
        if (GetObject(bitmap, Marshal.SizeOf<BitmapInfo>(), out var info) == 0) throw new Win32Exception();
        if (info.Width <= 0 || info.Height <= 0 || (long)info.Width * info.Height > ImageStore.MaxPixels) throw new InvalidDataException();
        var size = checked(40 + info.Width * info.Height * 4);
        if (size > maxPayloadBytes) throw new CaptureQueueFullException();
        var header = new byte[40];
        BitConverter.GetBytes(40).CopyTo(header, 0); BitConverter.GetBytes(info.Width).CopyTo(header, 4); BitConverter.GetBytes(-info.Height).CopyTo(header, 8);
        BitConverter.GetBytes((ushort)1).CopyTo(header, 12); BitConverter.GetBytes((ushort)32).CopyTo(header, 14);
        var dib = new byte[size];
        header.CopyTo(dib, 0);
        var pinned = GCHandle.Alloc(dib, GCHandleType.Pinned);
        var dc = GetDC(0);
        try { if (GetDIBits(dc, bitmap, 0, (uint)info.Height, pinned.AddrOfPinnedObject() + 40, header, 0) == 0) throw new Win32Exception(); }
        finally { ReleaseDC(0, dc); pinned.Free(); }
        header.CopyTo(dib, 0);
        for (var i = 43; i < dib.Length; i += 4) dib[i] = 255;
        return dib;
    }
    [StructLayout(LayoutKind.Sequential)] private struct BitmapInfo { public int Type, Width, Height, WidthBytes; public ushort Planes, Bits; public nint Pixels; }
    [DllImport("gdi32.dll", EntryPoint = "GetObjectW")] private static extern int GetObject(nint h, int size, out BitmapInfo info);
    [DllImport("gdi32.dll")] private static extern int GetDIBits(nint dc, nint bitmap, uint start, uint lines, nint bits, byte[] info, uint usage);
    [DllImport("user32.dll")] private static extern nint GetDC(nint h);
    [DllImport("user32.dll")] private static extern int ReleaseDC(nint h, nint dc);
    public void WriteText(string text)
    {
        if (!OpenClipboard(hwnd)) throw new Win32Exception(Marshal.GetLastWin32Error());
        try
        {
            if (!EmptyClipboard()) throw new Win32Exception();
            Put(13, Encoding.Unicode.GetBytes(text + '\0')); Put(marker, Encoding.Unicode.GetBytes(token + '\0'));
            ownSequence = Sequence;
        }
        finally { CloseClipboard(); }
    }
    private static byte[]? ReadBytes(uint format, int limit, int maxPayloadBytes = int.MaxValue)
    {
        var handle = GetClipboardData(format); if (handle == 0) return null;
        var size = GlobalSize(handle); if (size == 0 || size > (nuint)limit) return null;
        if (size > (nuint)Math.Max(0, maxPayloadBytes)) throw new CaptureQueueFullException();
        var pointer = GlobalLock(handle); if (pointer == 0) return null;
        try { var bytes = new byte[(int)size]; Marshal.Copy(pointer, bytes, 0, bytes.Length); return bytes; }
        finally { GlobalUnlock(handle); }
    }
    private static void Put(uint format, byte[] bytes)
    {
        var handle = GlobalAlloc(0x42, (nuint)bytes.Length); if (handle == 0) throw new OutOfMemoryException();
        var pointer = GlobalLock(handle);
        if (pointer == 0) { GlobalFree(handle); throw new Win32Exception(); }
        try { Marshal.Copy(bytes, 0, pointer, bytes.Length); } finally { GlobalUnlock(handle); }
        if (SetClipboardData(format, handle) == 0) { GlobalFree(handle); throw new Win32Exception(); }
    }
    [DllImport("user32.dll", SetLastError = true)] private static extern bool OpenClipboard(nint hwnd);
    [DllImport("user32.dll")] private static extern bool CloseClipboard();
    [DllImport("user32.dll")] private static extern bool EmptyClipboard();
    [DllImport("user32.dll")] private static extern nint GetClipboardData(uint format);
    [DllImport("user32.dll")] private static extern nint GetClipboardOwner();
    [DllImport("user32.dll")] private static extern nint SetClipboardData(uint format, nint memory);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] internal static extern uint RegisterClipboardFormat(string name);
    [DllImport("user32.dll")] private static extern uint GetClipboardSequenceNumber();
    [DllImport("shell32.dll", CharSet = CharSet.Unicode)] private static extern uint DragQueryFile(nint drop, uint index, StringBuilder? path, uint capacity);
    [DllImport("kernel32.dll")] private static extern nuint GlobalSize(nint memory);
    [DllImport("kernel32.dll")] private static extern nint GlobalLock(nint memory);
    [DllImport("kernel32.dll")] private static extern bool GlobalUnlock(nint memory);
    [DllImport("kernel32.dll")] private static extern nint GlobalAlloc(uint flags, nuint size);
    [DllImport("kernel32.dll")] private static extern nint GlobalFree(nint memory);
}
