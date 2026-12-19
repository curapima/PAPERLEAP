using PAPERLEAP.Domain;

namespace PAPERLEAP.Rendering;

public enum RenderPriority
{
    Background = 0,
    Prefetch = 1,
    Visible = 2,
    Immediate = 3
}

public enum RenderPurpose
{
    Page,
    Tile,
    Thumbnail
}

[Flags]
public enum RenderFlags
{
    None = 0,
    Annotations = 1,
    EnhanceMonochrome = 2,
    AiDenoise = 4,
    ComicHd = 8
}

public readonly record struct PageRegion(double X, double Y, double Width, double Height)
{
    public static PageRegion Full { get; } = new(0, 0, 1, 1);

    public bool IsFull => this == Full;

    public PageRegion Validate()
    {
        if (!double.IsFinite(X) || !double.IsFinite(Y) ||
            !double.IsFinite(Width) || !double.IsFinite(Height) ||
            X < 0 || Y < 0 || Width <= 0 || Height <= 0 ||
            X + Width > 1 || Y + Height > 1)
        {
            throw new ArgumentOutOfRangeException(nameof(PageRegion), "页面区域必须位于 0..1 的页面坐标内。");
        }

        return this;
    }
}

public sealed record RenderRequest(
    int PageIndex,
    int TargetPixelWidth,
    PageRegion Region,
    RenderPurpose Purpose = RenderPurpose.Page,
    RenderPriority Priority = RenderPriority.Visible,
    RenderFlags Flags = RenderFlags.Annotations,
    uint BackgroundColor = 0xFFFFFFFF,
    int? TargetPixelHeight = null)
{
    private bool IsFullPage => Purpose == RenderPurpose.Page && Region.IsFull;
    public bool ComicHd => IsFullPage && Flags.HasFlag(RenderFlags.ComicHd);
    public bool AiDenoise => IsFullPage && !ComicHd && Flags.HasFlag(RenderFlags.AiDenoise);
    public bool UsesAi => ComicHd || AiDenoise;
    public bool EnhanceMonochrome => IsFullPage && !UsesAi && Flags.HasFlag(RenderFlags.EnhanceMonochrome);

    public bool IsDisplaySized => IsFullPage && (TargetPixelHeight > 0 || UsesAi || EnhanceMonochrome);

    public static bool FitsAiInput(int width, int height) =>
        width is >= 2 and <= 8192 && height is >= 2 and <= 8192 && (long)width * height <= 4_194_304;

    internal bool AllowNativeInput { get; init; }

    // Let the model see the original pixels before an upscale or a small reduction.
    // Larger reductions use the codec's downsampling to bound inference work.
    public bool UseNativeImage(int width, int height, int outputWidth, int outputHeight) =>
        AllowNativeInput && UsesAi && FitsAiInput(width, height) && width <= outputWidth * 1.5 &&
        (long)outputWidth * outputHeight <= MonochromeEnhancer.MaxPixels;

    public static RenderRequest FullPage(
        int pageIndex,
        int targetPixelWidth,
        RenderPriority priority = RenderPriority.Visible) =>
        new(pageIndex, targetPixelWidth, PageRegion.Full, RenderPurpose.Page, priority);

    public static RenderRequest ForReader(
        int pageIndex, int pixelWidth, double displayHeight, PageLayoutSettings? layout, RenderPriority priority)
    {
        if (layout is null) return FullPage(pageIndex, pixelWidth, priority);

        var mode = layout.ComicHd ? RenderFlags.ComicHd : layout.AiDenoise ? RenderFlags.AiDenoise
            : layout.EnhanceMonochrome ? RenderFlags.EnhanceMonochrome : RenderFlags.None;
        return new RenderRequest(pageIndex, pixelWidth, PageRegion.Full, Priority: priority,
            Flags: RenderFlags.Annotations | mode,
            TargetPixelHeight: (int)Math.Round(displayHeight * layout.DpiScale));
    }

    // Snap both axes to the device grid. Never stretch a preview, an oversized
    // page or a page whose natural dimensions just replaced a placeholder.
    public int ResolvePixelHeight(int naturalHeight) =>
        IsFullPage && TargetPixelHeight is int height && height > 0 && Math.Abs((long)height - naturalHeight) <= 2
            ? height
            : naturalHeight;
}
