using System.Runtime.CompilerServices;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace PAPERLEAP.Rendering;

// UI-specific conversion stays outside the document backend and scheduler. The weak table
// reuses a frozen WPF bitmap while the corresponding core cache entry remains alive.
public static class WpfBitmapAdapter
{
    private static readonly ConditionalWeakTable<RenderedPage, BitmapSource> Images = new();

    public static Task<BitmapSource> ToBitmapSourceAsync(RenderedPage page,
        CancellationToken cancellationToken) =>
        Images.TryGetValue(page, out var image)
            ? Task.FromResult(image)
            : Task.Run(() => ToBitmapSource(page), cancellationToken);

    public static BitmapSource ToBitmapSource(RenderedPage page) =>
        Images.GetValue(page, static rendered =>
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
