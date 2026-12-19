using System.Buffers;
using System.Numerics;

namespace PAPERLEAP.Rendering;

/// <summary>Sharpens soft strokes in an owned Gray8 or BGRA32 page before it enters the cache.</summary>
public static class MonochromeEnhancer
{
    // At extreme zoom keep the pixel-aligned render without a large readback or filter pass.
    public const int MaxPixels = 12_000_000;

    public static bool Apply(
        Span<byte> pixels, int width, int height, int stride, bool gray8, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (width < 5 || height < 5 || (long)width * height > MaxPixels) return false;
        var step = gray8 ? 1 : 4;
        if (stride < width * step || (long)stride * height > pixels.Length)
            throw new ArgumentException("Invalid page buffer.", nameof(pixels));
        if (!gray8 && !LooksMonochrome(pixels, width, height, stride)) return false;

        // At large display sizes, sample across the wider, interpolated edge.
        // Retain original rows so in-place writes cannot feed back into the filter.
        var spacing = Math.Min(width, height) >= 1280 ? 2 : 1;
        var radius = 2 * spacing;
        var rowCount = 2 * radius + 1;
        var pitch = width + Vector<short>.Count;
        var rows = ArrayPool<short>.Shared.Rent(rowCount * pitch);
        try
        {
            // Only the last vector reads the padding. Ignore those lanes on write.
            for (var i = 0; i < rowCount; i++)
            {
                rows.AsSpan(i * pitch + width, Vector<short>.Count).Clear();
            }

            var changed = false;
            for (var y = 0; y < height; y++)
            {
                if ((y & 31) == 0) cancellationToken.ThrowIfCancellationRequested();
                var line = rows.AsSpan(y % rowCount * pitch, width);
                var source = pixels.Slice(y * stride, width * step);
                for (var x = 0; x < width; x++)
                {
                    line[x] = source[x * step + (gray8 ? 0 : 1)];
                }

                if (y < 2 * radius) continue;
                var output = pixels.Slice((y - radius) * stride, width * step);
                changed |= SharpenRow(rows, pitch, y - radius, output, step, spacing);
            }

            return changed;
        }
        finally
        {
            ArrayPool<short>.Shared.Return(rows);
        }
    }

    private static bool LooksMonochrome(ReadOnlySpan<byte> pixels, int width, int height, int stride)
    {
        var samples = 0;
        var colored = 0;
        var dx = Math.Max(1, width / 96);
        var dy = Math.Max(1, height / 96);
        for (var y = dy / 2; y < height; y += dy)
        {
            for (var x = dx / 2; x < width; x += dx)
            {
                if (!IsNeutral(pixels, y * stride + x * 4)) colored++;
                samples++;
            }
        }

        return colored * 100 <= samples;
    }

    private static bool IsNeutral(ReadOnlySpan<byte> pixels, int i) =>
        pixels[i + 3] == 255 && Math.Abs(pixels[i] - pixels[i + 1]) <= 10 &&
        Math.Abs(pixels[i + 2] - pixels[i + 1]) <= 10;

    private static bool SharpenRow(short[] rows, int pitch, int y, Span<byte> output, int step, int spacing)
    {
        var radius = spacing * 2;
        var rowCount = 2 * radius + 1;
        var center = y % rowCount * pitch;
        var above = (y - spacing) % rowCount * pitch;
        var below = (y + spacing) % rowCount * pitch;
        var top = (y - radius) % rowCount * pitch;
        var bottom = (y + radius) % rowCount * pitch;
        var end = output.Length / step - radius;
        var changed = false;
        for (var x = radius; x < end; x += Vector<short>.Count)
        {
            var c = new Vector<short>(rows, center + x);
            var l = new Vector<short>(rows, center + x - spacing);
            var r = new Vector<short>(rows, center + x + spacing);
            var u = new Vector<short>(rows, above + x);
            var d = new Vector<short>(rows, below + x);
            var nearMin = Vector.Min(c, Vector.Min(Vector.Min(l, r), Vector.Min(u, d)));
            var nearMax = Vector.Max(c, Vector.Max(Vector.Max(l, r), Vector.Max(u, d)));
            var ll = new Vector<short>(rows, center + x - radius);
            var rr = new Vector<short>(rows, center + x + radius);
            var uu = new Vector<short>(rows, top + x);
            var dd = new Vector<short>(rows, bottom + x);
            var min = Vector.Min(nearMin, Vector.Min(Vector.Min(ll, rr), Vector.Min(uu, dd)));
            var max = Vector.Max(nearMax, Vector.Max(Vector.Max(ll, rr), Vector.Max(uu, dd)));

            // A soft edge gains contrast at double the radius. A hard edge or alternating
            // screen usually doesn't. A dot has strong curvature along both axes.
            var range = max - min;
            var growth = range - (nearMax - nearMin);
            var dx = c + c - ll - rr;
            var dy = c + c - uu - dd;
            var dot = Vector.Min(Vector.Abs(dx), Vector.Abs(dy)) >> 1;
            var score = Vector.Min(range, growth * 3) - dot - new Vector<short>(40);
            var slope = Vector.Max(c - nearMin, nearMax - c);
            var weight = Vector.Min(score, (new Vector<short>(100) - slope) * 2);
            if (!Vector.GreaterThanAny(weight, Vector<short>.Zero)) continue;

            // Fixed-point gain (0..64). Cap darkening at 24 and brightening at 16
            // gray levels, then forbid new extrema on either side of an ink stroke.
            weight = Vector.Min(Vector.Max(weight, Vector<short>.Zero), new Vector<short>(64));
            var detail = (c * 4 - l - r - u - d) * 2 + dx + dy;
            detail = Vector.Min(Vector.Max(detail, new Vector<short>(-24 * 8)), new Vector<short>(16 * 8));
            var delta = (detail * weight + new Vector<short>(256)) >> 9;
            var result = Vector.Min(max, Vector.Max(min, c + delta));
            if (result == c) continue;

            var count = Math.Min(Vector<short>.Count, end - x);
            if (step == 1 && count == Vector<short>.Count)
            {
                // A full Gray8 vector can be stored without branching on each pixel.
                for (var i = 0; i < count; i++) output[x + i] = (byte)result[i];
                changed = true;
                continue;
            }

            for (var i = 0; i < count; i++)
            {
                if (result[i] == c[i]) continue;
                var offset = (x + i) * step;
                if (step == 1)
                {
                    output[offset] = (byte)result[i];
                    changed = true;
                }
                else if (IsNeutral(output, offset))
                {
                    var shift = result[i] - c[i];
                    output[offset] = (byte)Math.Clamp(output[offset] + shift, 0, 255);
                    output[offset + 1] = (byte)result[i];
                    output[offset + 2] = (byte)Math.Clamp(output[offset + 2] + shift, 0, 255);
                    changed = true;
                }
            }
        }

        return changed;
    }
}
