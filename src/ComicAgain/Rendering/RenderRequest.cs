namespace ComicAgain.Rendering;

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
    Annotations = 1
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
    uint BackgroundColor = 0xFFFFFFFF)
{
    public static RenderRequest FullPage(
        int pageIndex,
        int targetPixelWidth,
        RenderPriority priority = RenderPriority.Visible) =>
        new(pageIndex, targetPixelWidth, PageRegion.Full, RenderPurpose.Page, priority);
}
