using System.Runtime.InteropServices;

namespace Clip;

// A single SendInput batch neutralizes held modifiers, sends Ctrl+V, then restores
// the captured state. Holding Ctrl+Alt across successive queue hotkeys is supported.
internal static class PasteInput
{
    internal const uint KeyUp = 2;
    private const uint Extended = 1;
    // Release Alt before Ctrl so temporarily releasing the shortcut does not invoke a menu.
    private static readonly ushort[] Modifiers = { 0xA4, 0xA5, 0xA0, 0xA1, 0x5B, 0x5C, 0xA2, 0xA3 };

    internal static ushort[] HeldModifiers(Func<int, bool> isDown) => Modifiers.Where(key => isDown(key)).ToArray();
    internal static Input[] Create(ushort[] held)
    {
        var inputs = held.Select(key => Key(key, true)).ToList();
        inputs.AddRange(new[] { Key(0xA2, false), Key(0x56, false), Key(0x56, true), Key(0xA2, true) });
        inputs.AddRange(held.Reverse().Select(key => Key(key, false)));
        return inputs.ToArray();
    }
    internal static Input[] Recover(ushort[] held) =>
        new[] { Key(0x56, true) }.Concat(Modifiers.Select(key => Key(key, true)))
            .Concat(held.Reverse().Select(key => Key(key, false))).ToArray();

    private static Input Key(ushort key, bool up) => new()
    {
        Type = 1, KeyCode = key,
        Flags = (up ? KeyUp : 0) | (key is 0xA3 or 0xA5 or 0x5B or 0x5C ? Extended : 0)
    };

    [StructLayout(LayoutKind.Explicit, Size = 40)]
    internal struct Input
    {
        [FieldOffset(0)] public uint Type;
        [FieldOffset(8)] public ushort KeyCode;
        [FieldOffset(10)] public ushort Scan;
        [FieldOffset(12)] public uint Flags;
        [FieldOffset(16)] public uint Time;
        [FieldOffset(24)] public nuint Extra;
    }
}
