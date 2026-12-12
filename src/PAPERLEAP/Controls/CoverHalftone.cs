using System.Buffers;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace PAPERLEAP.Controls;

internal readonly record struct ScreenSize(int Width, int Height, int Step)
{
    public static ScreenSize FromView(double width, double height, double dpi)
    {
        // Keep the grid on pixel boundaries and bound the texture even on very large desktops.
        const int maxPixels = 3840 * 2160;
        var scale = Math.Min(dpi, Math.Sqrt(maxPixels / (width * height)));
        scale = Math.Min(scale, 8192 / Math.Max(width, height));
        // A one-pixel mismatch across the window can introduce moiré at fractional DPI.
        var w = Math.Max(1, (int)Math.Round(width * scale));
        var h = Math.Max(1, (int)Math.Round(height * scale));
        return new(w, Math.Min(h, maxPixels / w), Math.Clamp((int)Math.Round(3 * scale), 2, 9));
    }
}

internal static class CoverHalftone
{
    private const byte Paper = 248;
    private const byte Ink = 118;
    private const int Levels = 20;

    // All three channels share dot centres. Store one quadrant of each circular stamp.
    private readonly record struct Sample(int Left, int Right, int Top, int Bottom, byte Value);
    private static readonly Sample[][][] Stamps = Enumerable.Range(0, 10).Select(CreateStamps).ToArray();

    private static Sample[][] CreateStamps(int step)
    {
        var pitch = step * 2;
        var stamps = new Sample[Levels + 1][];
        stamps[0] = [];
        for (var tone = 1; tone <= Levels; tone++)
        {
            var samples = new List<Sample>();
            var radius = step * 0.746 * Math.Sqrt((double)tone / Levels);
            for (var y = 0; y < step; y++)
            for (var x = 0; x < step; x++)
            {
                var dx = x + 0.5 - step;
                var dy = y + 0.5 - step;
                var coverage = Math.Clamp(radius + 0.5 - Math.Sqrt(dx * dx + dy * dy), 0, 1);
                var value = (byte)Math.Round(Paper - (Paper - Ink) * coverage);
                if (value < Paper) samples.Add(new Sample(x * 3, (pitch - 1 - x) * 3, y, pitch - 1 - y, value));
            }
            stamps[tone] = samples.ToArray();
        }
        return stamps;
    }

    internal static BitmapSource Render(BitmapSource cover, ScreenSize size, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var (width, height, step) = size;
        var pitch = 2 * step;
        var stamps = Stamps[step];
        var sourceWidth = Math.Min(512, cover.PixelWidth);
        var sourceHeight = Math.Min(2 * sourceWidth, cover.PixelHeight);
        var scratch = ArrayPool<byte>.Shared.Rent(sourceWidth * sourceHeight * 4);
        // Padding lets the edge dots use the same stamp as all other dots.
        var stride = (width + pitch * 2) * 3;
        var pixels = ArrayPool<byte>.Shared.Rent(stride * (height + pitch * 2));
        try
        {
            var crop = new Int32Rect((cover.PixelWidth - sourceWidth) / 2, (cover.PixelHeight - sourceHeight) / 5,
                sourceWidth, sourceHeight);
            var source = new FormatConvertedBitmap(cover, PixelFormats.Pbgra32, null, 0);
            var sourceStride = sourceWidth * 4;
            source.CopyPixels(crop, scratch, sourceStride, 0);
            // Composite premultiplied thumbnail colors onto white before sampling edges.
            for (var i = 0; i < sourceStride * sourceHeight; i += 4)
            {
                var white = 255 - scratch[i + 3];
                if (white == 0) continue;
                scratch[i] += (byte)white;
                scratch[i + 1] += (byte)white;
                scratch[i + 2] += (byte)white;
            }
            var scale = Math.Min((double)sourceWidth / width, (double)sourceHeight / height);
            var left = (sourceWidth - width * scale) / 2;
            var top = (sourceHeight - height * scale) * 0.2;
            pixels.AsSpan(0, stride * (height + pitch * 2)).Fill(Paper);
            for (var y = 0; y < height + step; y += step)
            {
                token.ThrowIfCancellationRequested();
                var sy = Math.Min((int)(top + y * scale), sourceHeight - 1);
                for (var x = y % pitch; x < width + step; x += pitch)
                {
                    var sx = Math.Min((int)(left + x * scale), sourceWidth - 1);
                    var sample = sy * sourceStride + sx * 4;
                    var offset = y * stride + x * 3;
                    var sharpen = sx > 0 && sx < sourceWidth - 1 && sy > 0 && sy < sourceHeight - 1;
                    for (var channel = 0; channel < 3; channel++)
                    {
                        var tone = ReadTone(scratch, sample + channel, sourceStride, sharpen);
                        foreach (ref readonly var dot in stamps[tone].AsSpan())
                        {
                            var upper = offset + channel + dot.Top * stride;
                            var lower = offset + channel + dot.Bottom * stride;
                            pixels[upper + dot.Left] = Math.Min(pixels[upper + dot.Left], dot.Value);
                            pixels[upper + dot.Right] = Math.Min(pixels[upper + dot.Right], dot.Value);
                            pixels[lower + dot.Left] = Math.Min(pixels[lower + dot.Left], dot.Value);
                            pixels[lower + dot.Right] = Math.Min(pixels[lower + dot.Right], dot.Value);
                        }
                    }
                }
            }
            token.ThrowIfCancellationRequested();
            var raster = BitmapSource.Create(width + pitch * 2, height + pitch * 2, 96, 96,
                PixelFormats.Bgr24, null, pixels, stride);
            raster.Freeze();
            var result = new CroppedBitmap(raster, new Int32Rect(step, step, width, height));
            result.Freeze();
            return result;
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(scratch);
            ArrayPool<byte>.Shared.Return(pixels);
        }
    }

    private static int ReadTone(byte[] buffer, int i, int stride, bool sharpen)
    {
        var value = (int)buffer[i];
        if (sharpen)
        {
            var neighbors = buffer[i - 4] + buffer[i + 4] + buffer[i - stride] + buffer[i + stride];
            value += (4 * value - neighbors) / 3;
        }
        var darkness = Math.Clamp(114 - value / 2, 0, 114);
        return (darkness * Levels + 57) / 114;
    }
}
