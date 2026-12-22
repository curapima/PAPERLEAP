using System.IO;
using PAPERLEAP.Domain;

namespace Paperleap.Mobile;

internal static class PageLimits
{
    public const int MaxImageBytes = 32 * 1024 * 1024;
    public const int MaxPages = 30_000;
    private const int MaxSide = 4096;
    private const int MaxPixels = 5_000_000;

    public static bool IsImage(string name) =>
        ComicFileTypes.IsImage(name) || Path.GetExtension(name).Equals(".webp", StringComparison.OrdinalIgnoreCase);

    public static string[]? ArchivePath(string name)
    {
        if (!IsImage(name)) return null;
        string[] parts = name.Replace('\\', '/').Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Any(p => p == "__MACOSX" || (p.StartsWith('.') && p != "."))) return null;
        return parts.Contains(".") ? parts.Where(p => p != ".").ToArray() : parts;
    }

    // NaturalStringComparer compares file names only. Compare directories first
    // so chapter 2 stays together instead of interleaving with chapter 10.
    public static int ComparePath(string[] left, string[] right)
    {
        for (int i = 0; i < Math.Min(left.Length, right.Length); i++)
        {
            int result = NaturalStringComparer.Instance.Compare(left[i], right[i]);
            if (result != 0) return result;
            result = string.CompareOrdinal(left[i], right[i]);
            if (result != 0) return result;
        }
        return left.Length.CompareTo(right.Length);
    }

    // Leave room for zoom within a 20 MB ARGB budget per decoded page.
    private static double Scale(int width, int height, int targetWidth, int targetHeight)
    {
        if (width <= 0 || height <= 0) throw new InvalidDataException("无法识别图片尺寸。");
        double fit = Math.Min((double)Math.Max(1, targetWidth) / width, (double)Math.Max(1, targetHeight) / height);
        double limit = Math.Min((double)MaxSide / Math.Max(width, height),
            Math.Sqrt(MaxPixels / ((double)width * height)));
        return Math.Min(fit * 1.5, limit);
    }

    public static (int Width, int Height) PdfSize(int width, int height, int targetWidth, int targetHeight)
    {
        double scale = Scale(width, height, targetWidth, targetHeight);
        return (Math.Max(1, (int)(width * scale)), Math.Max(1, (int)(height * scale)));
    }

    // BitmapFactory reliably subsamples in powers of two across codecs.
    public static int SampleSize(int width, int height, int targetWidth, int targetHeight)
    {
        double scale = Scale(width, height, targetWidth, targetHeight);
        int sample = 1;
        while (sample < (1 << 30))
        {
            long w = (width - 1) / sample + 1;
            long h = (height - 1) / sample + 1;
            if (sample * 2d * scale > 1 && w <= MaxSide && h <= MaxSide && w * h <= MaxPixels) break;
            sample *= 2;
        }
        return sample;
    }
}
