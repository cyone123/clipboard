using System.Text;
using RapidOcrNet;
using SkiaSharp;

namespace Clip;

internal static class OcrImageLayout
{
    internal static SKRectI FindContentBounds(ReadOnlySpan<uint> pixels, int width, int height)
    {
        var full = new SKRectI(0, 0, width, height);
        var background = pixels[0];
        if (pixels[width - 1] != background || pixels[(height - 1) * width] != background || pixels[^1] != background)
            return full;

        var left = width;
        var right = -1;
        var top = height;
        var bottom = -1;
        const int margin = 24;
        var maxCropArea = (long)width * height * 3 / 4;
        for (var y = 0; y < height; y++)
        {
            var row = pixels.Slice(y * width, width);
            var first = row.IndexOfAnyExcept(background);
            if (first < 0) continue;
            left = Math.Min(left, first);
            right = Math.Max(right, row.LastIndexOfAnyExcept(background));
            top = Math.Min(top, y);
            bottom = y;
            if ((long)(right - left + 1) * (bottom - top + 1) > maxCropArea) return full;
        }
        if (right < 0) return SKRectI.Empty;

        // Only trim exact background. Keep context around glyphs and avoid a crop for negligible savings.
        var bounds = new SKRectI(Math.Max(0, left - margin), Math.Max(0, top - margin),
            Math.Min(width, right + margin + 1), Math.Min(height, bottom + margin + 1));
        return (long)bounds.Width * bounds.Height <= maxCropArea ? bounds : full;
    }

    internal static string Format(TextBlock[] blocks)
    {
        var upsideDown = blocks.Length > 1 && blocks.All(block => block.AngleIndex == 1 && block.AngleScore >= 0.9f);
        var result = new StringBuilder();
        var previous = SKRectI.Empty;
        // RapidOCR returns image-space order. An entirely flipped page has the opposite reading order.
        foreach (var block in upsideDown ? blocks.Reverse() : blocks)
        {
            var points = block.BoxPoints;
            var bounds = new SKRectI(points.Min(point => point.X), points.Min(point => point.Y),
                points.Max(point => point.X), points.Max(point => point.Y));
            var text = block.Text.Trim();
            if (text.Length == 0) continue;
            if (result.Length > 0)
            {
                if (SameLine(previous, bounds, upsideDown)) result.Append(' ');
                else result.AppendLine();
            }
            result.Append(text);
            previous = bounds;
        }
        return result.ToString();
    }

    private static bool SameLine(SKRectI previous, SKRectI next, bool upsideDown)
    {
        var minHeight = Math.Min(previous.Height, next.Height);
        var overlap = Math.Min(previous.Bottom, next.Bottom) - Math.Max(previous.Top, next.Top);
        var gap = upsideDown ? previous.Left - next.Right : next.Left - previous.Right;
        return minHeight > 0 && overlap * 2 >= minHeight
            && gap >= -minHeight / 2 && gap <= 3 * Math.Max(previous.Height, next.Height);
    }
}
