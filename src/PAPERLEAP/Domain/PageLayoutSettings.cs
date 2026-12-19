namespace PAPERLEAP.Domain;

// The visible spread and speculative spreads must use the same geometry, before
// render-width bucketing. Deriving height from a bucketed bitmap causes cache misses.
public sealed record PageLayoutSettings(
    double AvailableWidth, double AvailableHeight, FitMode FitMode, double Zoom, double DpiScale,
    bool IsFullScreen = false, bool EnhanceMonochrome = false, bool AiDenoise = false)
{
    public const double FullScreenPageGap = 12;

    public int GetPixelWidth(double displayWidth) => EnhanceMonochrome || AiDenoise
        ? (int)Math.Round(displayWidth * DpiScale)
        : (int)Math.Ceiling(displayWidth * DpiScale);

    public PageLayoutSize[] Calculate(IReadOnlyList<PageSize> pages, int? maximumRenderWidth = null)
    {
        if (pages.Count == 0) return [];
        var gap = pages.Count < 2 ? 0 : (IsFullScreen ? FullScreenPageGap : 24d);
        var fittedHeight = (AvailableWidth - gap) / pages.Sum(page => page.AspectRatio);
        var baseHeight = FitMode switch
        {
            FitMode.FitWidth => fittedHeight,
            FitMode.ActualSize => pages.Max(page => page.Height) * 96d / 72d,
            _ => Math.Min(AvailableHeight, fittedHeight)
        };
        var height = Math.Max(128, baseHeight * Zoom);
        return pages.Select(page =>
        {
            var width = height * page.AspectRatio;
            // WPF rounds each page separately. Two rounded-up widths can trigger scrollbars.
            if (IsFullScreen && FitMode == FitMode.FitPage && Zoom <= 1)
            {
                width = Math.Floor(width * DpiScale + 1e-6) / DpiScale;
            }
            else
            {
                width = Math.Max(128, width);
            }
            var pixels = GetPixelWidth(width);
            return new PageLayoutSize(width, height,
                maximumRenderWidth is { } maximum ? Math.Min(pixels, maximum) : pixels);
        }).ToArray();
    }
}

public readonly record struct PageLayoutSize(double Width, double Height, int PixelWidth);
