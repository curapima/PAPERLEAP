using System.Runtime.CompilerServices;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace PAPERLEAP.Rendering;

// UI-specific conversion stays outside the document backend and scheduler. Native
// frozen bitmaps attached by image decoders bypass copying completely; managed BGRA
// pages reuse a frozen WPF bitmap while the corresponding core cache entry remains alive.
public static class WpfBitmapAdapter
{
    private static readonly ConditionalWeakTable<RenderedPage, BitmapSource> Images = new();

    public static bool TryGetCached(RenderedPage page, out BitmapSource? bitmap)
    {
        if (page.NativeHandle is BitmapSource native)
        {
            bitmap = native;
            return true;
        }

        return Images.TryGetValue(page, out bitmap);
    }

    public static Task<BitmapSource> ToBitmapSourceAsync(
        RenderedPage page,
        CancellationToken cancellationToken)
    {
        if (TryGetCached(page, out var image) && image is not null)
        {
            return Task.FromResult(image);
        }

        return Task.Run(() => ToBitmapSource(page), cancellationToken);
    }

    public static BitmapSource ToBitmapSource(RenderedPage page)
    {
        if (page.NativeHandle is BitmapSource native)
        {
            return native;
        }

        return Images.GetValue(page, static rendered =>
        {
            var bitmap = BitmapSource.Create(
                rendered.Width,
                rendered.Height,
                96,
                96,
                PixelFormats.Bgra32,
                null,
                rendered.Pixels,
                rendered.Stride);
            bitmap.Freeze();
            return bitmap;
        });
    }
}
