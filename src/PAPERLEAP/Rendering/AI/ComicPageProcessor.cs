using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace PAPERLEAP.Rendering;

internal static class ComicPageProcessor
{
    private static readonly LumaUpscaler Hd = new("comic-hd.onnx");
    private static readonly LumaUpscaler Denoise = new("spanv2-denoise.onnx");

    internal static bool Unavailable(bool comicHd) => (comicHd ? Hd : Denoise).Unavailable;

    internal static RenderedPage Apply(RenderedPage page, RenderRequest request, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (!request.UsesAi || !RenderRequest.FitsAiInput(page.Width, page.Height)) return page;

        var width = request.TargetPixelWidth;
        var height = request.ResolvePixelHeight((int)Math.Ceiling(width * (double)page.Height / page.Width));
        if (width <= 0 || height <= 0 || (long)width * height > MonochromeEnhancer.MaxPixels) return page;

        var gray = ReadLuma(page, request.AiDenoise, token, out var color);
        if (gray is null)
        {
            if (width == page.Width && height == page.Height) return page;
            return Freeze(Resize(WpfBitmapAdapter.ToBitmapSource(page), width, height, PixelFormats.Bgra32),
                width, height, PixelFormats.Bgra32);
        }

        var model = request.ComicHd ? Hd : Denoise;
        var restored = model.Run(gray, page.Width, page.Height, token);
        var scale = restored is null ? 1 : 2;
        var luma = restored ?? gray;
        if (width != page.Width * scale || height != page.Height * scale)
        {
            var bitmap = BitmapSource.Create(page.Width * scale, page.Height * scale, 96, 96,
                PixelFormats.Gray8, null, luma, page.Width * scale);
            luma = Resize(bitmap, width, height, PixelFormats.Gray8);
        }

        token.ThrowIfCancellationRequested();
        if (restored is null)
        {
            // Keep text legible on machines without DirectML. Never run the network on the CPU.
            MonochromeEnhancer.Apply(luma, width, height, width, true, token);
        }

        var correction = request.ComicHd && restored is not null;
        if (!color)
        {
            if (correction)
            {
                var original = width == page.Width && height == page.Height
                    ? gray
                    : Resize(WpfBitmapAdapter.ToBitmapSource(page), width, height, PixelFormats.Gray8);
                for (var i = 0; i < luma.Length; i++)
                {
                    if ((i & 65535) == 0) token.ThrowIfCancellationRequested();
                    var value = original[i];
                    luma[i] = (byte)(value + LimitCorrection(luma[i] - 128, value, value));
                }
            }

            return Freeze(luma, width, height, PixelFormats.Gray8);
        }
        var pixels = Resize(WpfBitmapAdapter.ToBitmapSource(page), width, height, PixelFormats.Bgra32);
        ApplyLuma(pixels, luma, correction, token);
        return Freeze(pixels, width, height, PixelFormats.Bgra32);
    }

    internal static byte[]? ReadLuma(RenderedPage page, bool monochromeOnly, CancellationToken token, out bool color)
    {
        color = false;
        var gray = GC.AllocateUninitializedArray<byte>(page.Width * page.Height);
        if (page.NativeHandle is BitmapSource native && native.Format == PixelFormats.Gray8)
        {
            native.CopyPixels(gray, page.Width, 0);
            return gray;
        }

        var pixels = page.Pixels;
        var colored = 0;
        for (var y = 0; y < page.Height; y++)
        {
            if ((y & 63) == 0) token.ThrowIfCancellationRequested();
            for (var x = 0; x < page.Width; x++)
            {
                var i = y * page.Stride + x * 4;
                var b = pixels[i];
                var g = pixels[i + 1];
                var r = pixels[i + 2];
                var alpha = pixels[i + 3];
                color |= b != g || r != g || alpha != 255;
                // A small stamp or a colored page number should not disable denoising.
                if (monochromeOnly && (alpha != 255 || Math.Abs(b - g) > 10 || Math.Abs(r - g) > 10))
                {
                    colored++;
                    if (colored > gray.Length / 100) return null;
                }
                var value = Luma(b, g, r);
                // Treat transparent margins as paper for inference only.
                gray[y * page.Width + x] = alpha == 255 ? value : (byte)(255 - (255 - value) * alpha / 255);
            }
        }

        return gray;
    }

    private static byte Luma(int b, int g, int r) => (byte)((29 * b + 150 * g + 77 * r + 128) >> 8);

    // Leave a quarter of the remaining headroom to keep shadow and highlight detail.
    private static int LimitCorrection(int delta, int min, int max) =>
        Math.Clamp(delta, -(min * 3 / 4), (255 - max) * 3 / 4);

    internal static void ApplyLuma(Span<byte> pixels, ReadOnlySpan<byte> luma, bool correction, CancellationToken token)
    {
        // Move the channels together within their shared headroom. Separate clamping
        // would tint saturated colors and produce colored outlines around lettering.
        for (var i = 0; i < luma.Length; i++)
        {
            if ((i & 65535) == 0) token.ThrowIfCancellationRequested();
            var p = i * 4;
            if (pixels[p + 3] != 255) continue;
            var b = pixels[p];
            var g = pixels[p + 1];
            var r = pixels[p + 2];
            var delta = luma[i] - (correction ? 128 : Luma(b, g, r));
            if (delta == 0) continue;
            var min = Math.Min(b, Math.Min(g, r));
            var max = Math.Max(b, Math.Max(g, r));
            delta = LimitCorrection(delta, min, max);
            pixels[p] = (byte)(b + delta);
            pixels[p + 1] = (byte)(g + delta);
            pixels[p + 2] = (byte)(r + delta);
        }
    }

    private static byte[] Resize(BitmapSource source, int width, int height, PixelFormat format)
    {
        if (source.PixelWidth != width || source.PixelHeight != height)
        {
            source = new TransformedBitmap(source,
                new ScaleTransform(width / (double)source.PixelWidth, height / (double)source.PixelHeight));
        }

        if (source.Format != format) source = new FormatConvertedBitmap(source, format, null, 0);
        var stride = width * (format.BitsPerPixel / 8);
        var pixels = GC.AllocateUninitializedArray<byte>(stride * height);
        source.CopyPixels(pixels, stride, 0);
        return pixels;
    }

    private static RenderedPage Freeze(byte[] data, int width, int height, PixelFormat format)
    {
        var bitmap = BitmapSource.Create(width, height, 96, 96, format, null, data, width * (format.BitsPerPixel / 8));
        bitmap.Freeze();
        return RenderedPage.FromNative(width, height, width * 4, bitmap,
            () => Resize(bitmap, width, height, PixelFormats.Bgra32));
    }
}
