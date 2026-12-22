namespace Paperleap.Mobile;

internal enum Quality { Original, Sharpen, ComicHD, Denoise }

internal static class Luminance
{
    public const int Border = 24, Tile = 384, Input = Tile + Border * 2, Output = Tile * 2;
    private static int Gray(int r, int g, int b) => (77 * r + 150 * g + 29 * b + 128) >> 8;

    public static byte[]? Extract(int[] rgb, bool monochrome, CancellationToken token)
    {
        var result = new byte[rgb.Length];
        int marks = 0;
        for (int i = 0; i < rgb.Length; i++)
        {
            if (i % 65536 == 0) token.ThrowIfCancellationRequested();
            int p = rgb[i], r = (p >> 16) & 255, g = (p >> 8) & 255, b = p & 255, a = p >>> 24;
            if (monochrome && (a < 250 || Math.Max(r, Math.Max(g, b)) - Math.Min(r, Math.Min(g, b)) > 12) &&
                ++marks > rgb.Length / 100) return null;
            result[i] = (byte)((Gray(r, g, b) * a + 127) / 255 + 255 - a);
        }
        return result;
    }

    public static int Adjust(int argb, int value, bool correction)
    {
        if (argb >>> 24 != 255) return argb;
        int r = (argb >> 16) & 255, g = (argb >> 8) & 255, b = argb & 255;
        int delta = value - (correction ? 128 : Gray(r, g, b));
        delta = Math.Clamp(delta, -Math.Min(r, Math.Min(g, b)) * 3 / 4, (255 - Math.Max(r, Math.Max(g, b))) * 3 / 4);
        return argb + delta * 0x010101;
    }

    public static void Sharpen(int[] pixels, byte[] gray, int w, int h, CancellationToken token)
    {
        for (int y = 1; y < h - 1; y++)
        {
            token.ThrowIfCancellationRequested();
            for (int x = 1; x < w - 1; x++)
            {
                int i = y * w + x;
                int edge = 4 * gray[i] - gray[i - 1] - gray[i + 1] - gray[i - w] - gray[i + w];
                if (Math.Abs(edge) < 10) continue;
                pixels[i] = Adjust(pixels[i], 128 + Math.Clamp(edge / 6, -22, 22), true);
            }
        }
    }

    private static int Reflect(int i, int size)
    {
        if (size == 1) return 0;
        int period = 2 * size - 2;
        int offset = Math.Abs(i % period);
        return Math.Min(offset, period - offset);
    }

    public static void Fill(byte[] gray, int w, int h, int x, int y, byte[] input)
    {
        Span<int> columns = stackalloc int[Input];
        for (int i = 0; i < Input; i++) columns[i] = Reflect(x + i - Border, w);
        for (int row = 0; row < Input; row++)
        {
            int start = Reflect(y + row - Border, h) * w;
            for (int col = 0; col < Input; col++) input[row * Input + col] = gray[start + columns[col]];
        }
    }
}
