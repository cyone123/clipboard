using System.Buffers.Binary;
using System.Runtime.InteropServices.WindowsRuntime;
using Windows.Graphics.Imaging;

namespace Clip;

internal static class DibCodec
{
    internal static SoftwareBitmap Decode(byte[] dib)
    {
        int I(int offset) => BinaryPrimitives.ReadInt32LittleEndian(dib.AsSpan(offset, 4));
        uint U(int offset) => BinaryPrimitives.ReadUInt32LittleEndian(dib.AsSpan(offset, 4));
        if (dib.Length < 40) throw new InvalidDataException();
        var header = I(0); var width = I(4); var signedHeight = I(8); var bits = BinaryPrimitives.ReadUInt16LittleEndian(dib.AsSpan(14, 2)); var compression = I(16);
        if (header < 40 || header > dib.Length || width <= 0 || signedHeight == int.MinValue || (bits != 24 && bits != 32) || compression is not (0 or 3 or 6)) throw new InvalidDataException("Unsupported DIB");
        var height = Math.Abs(signedHeight); ImageStore.ValidateDimensions((uint)width, (uint)height);
        var stride = checked((int)(((long)width * bits + 31) / 32 * 4));
        var masks = header == 40 && compression is 3 or 6 ? (compression == 6 ? 16 : 12) : 0;
        var colors = I(32); if (colors < 0 || colors > 256) throw new InvalidDataException();
        var offset = checked(header + masks + colors * 4);
        if ((long)offset + (long)stride * height > dib.Length) throw new InvalidDataException();
        uint r = 0xff0000, g = 0xff00, b = 0xff, a = bits == 32 ? 0xff000000 : 0;
        if (compression is 3 or 6)
        {
            r = U(40); g = U(44); b = U(48); a = (header >= 56 || masks == 16) ? U(52) : 0;
            if (r == 0 || g == 0 || b == 0 || (r & g) != 0 || (r & b) != 0 || (g & b) != 0 || ((r | g | b) & a) != 0) throw new InvalidDataException();
        }
        var pixels = new byte[checked(width * height * 4)]; var hasAlpha = false;
        for (var y = 0; y < height; y++)
        {
            var line = offset + (signedHeight > 0 ? height - y - 1 : y) * stride;
            for (var x = 0; x < width; x++)
            {
                var src = line + x * (bits / 8); var dst = (y * width + x) * 4;
                if (bits == 24) { pixels[dst] = dib[src]; pixels[dst + 1] = dib[src + 1]; pixels[dst + 2] = dib[src + 2]; pixels[dst + 3] = 255; }
                else
                {
                    var value = U(src); pixels[dst] = Channel(value, b); pixels[dst + 1] = Channel(value, g); pixels[dst + 2] = Channel(value, r); pixels[dst + 3] = a == 0 ? (byte)255 : Channel(value, a); hasAlpha |= pixels[dst + 3] != 0;
                }
            }
        }
        // Legacy BI_RGB has no defined alpha. An all-zero reserved channel means opaque.
        if (bits == 32 && compression == 0 && !hasAlpha) for (var p = 3; p < pixels.Length; p += 4) pixels[p] = 255;
        return SoftwareBitmap.CreateCopyFromBuffer(pixels.AsBuffer(), BitmapPixelFormat.Bgra8, width, height, BitmapAlphaMode.Straight);
    }
    private static byte Channel(uint value, uint mask)
    {
        if (mask == 0) return 0;
        var shift = System.Numerics.BitOperations.TrailingZeroCount(mask); var max = mask >> shift;
        if ((max & (max + 1)) != 0) throw new InvalidDataException("Non-contiguous DIB mask");
        return (byte)(((ulong)((value & mask) >> shift) * 255 + max / 2) / max);
    }
    internal static byte[] Encode(SoftwareBitmap bitmap)
    {
        var length = checked(bitmap.PixelWidth * bitmap.PixelHeight * 4); var pixels = new byte[length]; bitmap.CopyToBuffer(pixels.AsBuffer());
        var dib = new byte[124 + length];
        void Put(int offset, int value) => BinaryPrimitives.WriteInt32LittleEndian(dib.AsSpan(offset, 4), value);
        Put(0, 124); Put(4, bitmap.PixelWidth); Put(8, -bitmap.PixelHeight); dib[12] = 1; dib[14] = 32; Put(16, 3); Put(20, length);
        Put(40, 0x00ff0000); Put(44, 0x0000ff00); Put(48, 0x000000ff); Put(52, unchecked((int)0xff000000)); Put(56, 0x73524742); Put(108, 4);
        pixels.CopyTo(dib, 124); return dib;
    }
}
