namespace Paperleap.Mobile;

// Fractions of the original width also work when enhancement changes the bitmap resolution.
internal readonly record struct PageEdges(float Left, float Right)
{
    public static PageEdges Measure(int width, int height, Action<int[], int, int> readStrip)
    {
        const int strip = 16;
        int limit = width * 15 / 100;
        if (limit < 2 || height <= 0) return default;

        // Keep edge probes exact-sized (1 column) so Android JNI GetPixels does not
        // marshal an oversized pooled buffer on every page.
        var edge = new int[height];
        bool right = IsBlankEdge(width - 1);
        if (IsBlankEdge(0) == right) return default;

        var pixels = new int[Math.Min(strip, limit) * height];
        int blank = BlankColumns(right);
        if (blank < Math.Max(2, width / 100) || blank > limit) return default;
        float fraction = (float)blank / width;
        return right ? new(0, fraction) : new(fraction, 0);

        bool IsBlankEdge(int x)
        {
            readStrip(edge, x, 1);
            return IsBlankColumn(edge, 0, 1);
        }

        bool IsBlankColumn(int[] buffer, int x, int stride)
        {
            for (int i = x; i < stride * height; i += stride)
            {
                int pixel = buffer[i];
                if (pixel != -1 && (pixel >>> 24) != 0) return false;
            }
            return true;
        }

        int BlankColumns(bool fromRight)
        {
            for (int offset = 1; offset <= limit; offset += strip)
            {
                int count = Math.Min(strip, limit + 1 - offset);
                var target = count * height == pixels.Length ? pixels : new int[count * height];
                readStrip(target, fromRight ? width - offset - count : offset, count);
                for (int column = 0; column < count; column++)
                {
                    int x = fromRight ? count - 1 - column : column;
                    if (!IsBlankColumn(target, x, count)) return offset + column;
                }
            }
            return limit + 1;
        }
    }
}
