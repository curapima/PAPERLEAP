namespace PAPERLEAP.Domain;

// The visible spread and speculative spreads must use the same geometry, before
// render-width bucketing. Deriving height from a bucketed bitmap causes cache misses.
public sealed record PageLayoutSettings(
    double AvailableWidth, double AvailableHeight, FitMode FitMode, double Zoom, double DpiScale)
{
    public PageLayoutSize[] Calculate(IReadOnlyList<PageSize> pages, int? maximumRenderWidth = null)
    {
        if (pages.Count == 0) return [];
        var gap = pages.Count > 1 ? 24d : 0;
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
            var width = Math.Max(128, height * page.AspectRatio);
            var pixels = (int)Math.Ceiling(width * DpiScale);
            return new PageLayoutSize(width, height,
                maximumRenderWidth is { } maximum ? Math.Min(pixels, maximum) : pixels);
        }).ToArray();
    }
}

public readonly record struct PageLayoutSize(double Width, double Height, int PixelWidth);
