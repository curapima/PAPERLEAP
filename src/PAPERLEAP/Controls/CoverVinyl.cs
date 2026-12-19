using System.Buffers;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace PAPERLEAP.Controls;

internal readonly record struct ScreenSize(int Width, int Height, double Scale)
{
    public static ScreenSize FromView(double width, double height, double dpi)
    {
        const int maxPixels = 3840 * 2160;
        var scale = Math.Min(dpi, Math.Sqrt(maxPixels / (width * height)));
        scale = Math.Min(scale, 8192 / Math.Max(width, height));
        var w = Math.Max(1, (int)Math.Round(width * scale));
        var h = Math.Max(1, (int)Math.Round(height * scale));
        return new(w, Math.Min(h, maxPixels / w), scale);
    }
}

internal static class CoverVinyl
{
    private const byte Paper = 248;
    private const double GrooveSpacing = 4.4;
    private const double MinLineWidth = 1.8;
    private const double MaxLineWidth = 2.38;

    private static void PrepareTones(byte[] pixels, int width, int height, CancellationToken token)
    {
        // Composite on paper once. Use the spare alpha channel for unadjusted darkness.
        for (var y = 0; y < height; y++)
        {
            token.ThrowIfCancellationRequested();
            for (var x = 0; x < width; x++)
            {
                var p = 4 * (y * width + x);
                var alpha = pixels[p + 3];
                var luma = (29 * pixels[p] + 150 * pixels[p + 1] + 77 * pixels[p + 2] + 128) >> 8;
                pixels[p + 3] = (byte)Math.Max(0, alpha - luma);
                var paper = (Paper * (255 - alpha) + 127) / 255;
                for (var c = 0; c < 3; c++)
                    pixels[p + c] = (byte)(pixels[p + c] + paper);
            }
        }
    }

    private readonly record struct Sample(int Start, int End, int Weight)
    {
        public static Sample At(double position, int length, int stride)
        {
            position = Math.Clamp(position, 0, length - 1);
            var start = (int)position;
            return new(start * stride, Math.Min(start + 1, length - 1) * stride,
                (int)((position - start) * 256));
        }
    }

    private static int Interpolate(byte[] pixels, Sample row, Sample column, int channel)
    {
        var left = column.Start + channel;
        var right = column.End + channel;
        var upper = pixels[row.Start + left] * (256 - column.Weight) + pixels[row.Start + right] * column.Weight;
        var lower = pixels[row.End + left] * (256 - column.Weight) + pixels[row.End + right] * column.Weight;
        return (upper * (256 - row.Weight) + lower * row.Weight) >> 16;
    }

    internal static BitmapSource Render(BitmapSource cover, ScreenSize size, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var (width, height, scale) = size;
        var sourceWidth = Math.Min(512, cover.PixelWidth);
        var sourceHeight = Math.Min(2 * sourceWidth, cover.PixelHeight);
        var sourceStride = sourceWidth * 4;
        var scratch = ArrayPool<byte>.Shared.Rent(sourceStride * sourceHeight);
        var stride = width * 3;
        var pixels = ArrayPool<byte>.Shared.Rent(stride * height);
        try
        {
            var crop = new Int32Rect((cover.PixelWidth - sourceWidth) / 2, (cover.PixelHeight - sourceHeight) / 5,
                sourceWidth, sourceHeight);
            var source = new FormatConvertedBitmap(cover, PixelFormats.Pbgra32, null, 0);
            source.CopyPixels(crop, scratch, sourceStride, 0);
            PrepareTones(scratch, sourceWidth, sourceHeight, token);

            // Fill the entire view at the cover's aspect ratio, favoring the upper artwork.
            var ratio = Math.Min((double)sourceWidth / width, (double)sourceHeight / height);
            var left = (sourceWidth - width * ratio) / 2;
            var top = (sourceHeight - height * ratio) * 0.15;
            // The center stays below the window so only open arcs cross the drawing.
            var centerX = width * 0.375;
            var centerY = height * 1.375;
            var pixelScale = Math.Max(1, scale);
            var pitch = GrooveSpacing * pixelScale;
            var minHalfWidth = MinLineWidth * pixelScale / 2;
            var halfWidthPerTone = (MaxLineWidth - MinLineWidth) * pixelScale / (2 * 255);
            var columns = new Sample[width];
            for (var x = 0; x < width; x++)
            {
                columns[x] = Sample.At(left + (x + 0.5) * ratio - 0.5, sourceWidth, 4);
            }
            var options = new ParallelOptions { CancellationToken = token, MaxDegreeOfParallelism = 4 };
            Parallel.For(0, height, options, y =>
            {
                token.ThrowIfCancellationRequested();
                var row = Sample.At(top + (y + 0.5) * ratio - 0.5, sourceHeight, sourceStride);
                var offset = y * stride;
                var dy = y - centerY;
                for (var x = 0; x < width; x++)
                {
                    var column = columns[x];
                    var tone = Interpolate(scratch, row, column, 3);

                    // Preserve pale colors on the arcs. Only near-white paper drops out.
                    var dx = x - centerX;
                    var turns = Math.Sqrt(dx * dx + dy * dy) / pitch;
                    var distance = Math.Abs(turns - Math.Round(turns)) * pitch;
                    var halfWidth = minHalfWidth + tone * halfWidthPerTone;
                    var coverage = tone <= 8 ? 0 : Math.Clamp(halfWidth + 0.5 - distance, 0, 1);
                    if (coverage == 0)
                    {
                        pixels[offset] = pixels[offset + 1] = pixels[offset + 2] = Paper;
                        offset += 3;
                        continue;
                    }
                    for (var c = 0; c < 3; c++)
                    {
                        var color = Interpolate(scratch, row, column, c);
                        pixels[offset++] = (byte)Math.Round(Paper + (color - Paper) * coverage);
                    }
                }
            });
            token.ThrowIfCancellationRequested();
            var result = BitmapSource.Create(width, height, 96, 96, PixelFormats.Bgr24, null, pixels, stride);
            result.Freeze();
            return result;
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(scratch);
            ArrayPool<byte>.Shared.Return(pixels);
        }
    }
}
