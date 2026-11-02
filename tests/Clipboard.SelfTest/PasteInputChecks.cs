using Clip;
using System.Runtime.InteropServices;

internal static class PasteInputChecks
{
    internal static void Run(Action<bool, string> check)
    {
        check(Marshal.SizeOf<PasteInput.Input>() == 40, "paste input matches the x64 Win32 INPUT ABI");
        // Model the recipient's key state and inspect the state at the actual V key-down,
        // including restoring the caller's state after the entire batch.
        foreach (var initial in new ushort[][]
        {
            Array.Empty<ushort>(), new ushort[] { 0xA2, 0xA4 }, new ushort[] { 0xA3, 0xA5 },
            new ushort[] { 0xA2, 0xA5 }, new ushort[] { 0xA2, 0xA4, 0xA0, 0x5B },
            new ushort[] { 0xA2, 0xA3, 0xA4, 0xA5, 0xA0, 0xA1, 0x5B, 0x5C }
        })
        {
            var state = initial.ToHashSet(); var held = PasteInput.HeldModifiers(key => state.Contains((ushort)key));
            var sequence = PasteInput.Create(held); var pasteCount = 0;
            foreach (var input in sequence)
            {
                var up = (input.Flags & PasteInput.KeyUp) != 0;
                if (input.KeyCode == 0x56 && !up)
                {
                    if (!state.SetEquals(new ushort[] { 0xA2 })) throw new Exception("Paste is contaminated by held shortcut modifiers");
                    pasteCount++;
                }
                if (up) state.Remove(input.KeyCode); else state.Add(input.KeyCode);
            }
            check(pasteCount == 1 && state.SetEquals(initial), $"paste works with held modifiers [{string.Join(',', initial.Select(k => k.ToString("X2")))}] and restores their state");
            for (var sent = 1; sent < sequence.Length; sent++)
            {
                state = initial.ToHashSet();
                foreach (var input in sequence.Take(sent).Concat(PasteInput.Recover(held)))
                    if ((input.Flags & PasteInput.KeyUp) != 0) state.Remove(input.KeyCode); else state.Add(input.KeyCode);
                if (!state.SetEquals(initial)) throw new Exception("Partial input recovery leaves incorrect key state");
            }
        }
        check(true, "partial input recovery releases generated keys and restores all captured modifier combinations");
        var right = PasteInput.Create(new ushort[] { 0xA3, 0xA5 });
        check(right.Where(i => i.KeyCode is 0xA3 or 0xA5).All(i => (i.Flags & 1) != 0), "right Ctrl and right Alt use extended keyboard events");
    }
}
