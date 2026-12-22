namespace Paperleap.Mobile;

// Source aspect ratios stay constant. Both pages have a common display height
// and the whole spread, including the gutter, moves under the user's fingers.
internal sealed class ReaderGeometry
{
    private readonly float _viewportWidth, _viewportHeight;
    private readonly float _height, _first, _second, _gap;

    public float Left { get; private set; }
    public float Top { get; private set; }
    public float Zoom { get; private set; } = 1;
    public float FirstWidth => Zoom * _first;
    public float SecondWidth => Zoom * _second;
    public float SecondLeft => Left + FirstWidth + Zoom * _gap;
    public float Height => Zoom * _height;
    public float Width => Zoom * (_first + _gap + _second);
    public PageEdges Edges { get; }

    public ReaderGeometry(float width, float height, float firstAspect, float secondAspect, float gap, bool fitWidth,
        float margin = 0, float portraitMargin = 0, PageEdges edges = default)
    {
        _viewportWidth = width;
        _viewportHeight = height;
        var portrait = height > width;
        Edges = portrait && secondAspect == 0 ? edges : default;
        firstAspect *= 1 - Edges.Left - Edges.Right;
        var vertical = portrait || fitWidth ? 0 : height * Math.Clamp(margin, 0, .15f);
        var horizontal = portrait ? MathF.Round(width * Math.Clamp(portraitMargin, 0, .15f)) : vertical;
        _gap = secondAspect == 0 ? 0 : Math.Min(gap, width / 2);
        var fullWidthHeight = (width - 2 * horizontal - _gap) / (firstAspect + secondAspect);
        _height = fitWidth ? fullWidthHeight : Math.Min(height - 2 * vertical, fullWidthHeight);
        _first = _height * firstAspect;
        _second = _height * secondAspect;
        Pan(0, 0);
    }

    public static (int Left, int Right) SafeSides(bool portrait, int left, int right)
    {
        var side = Math.Max(left, right);
        return portrait ? (side, side) : (left, right);
    }

    public void ZoomAt(float factor, float x, float y)
    {
        var previous = Zoom;
        Zoom = Math.Clamp(Zoom * factor, 1, 5);
        var ratio = Zoom / previous;
        Pan((x - Left) * (1 - ratio), (y - Top) * (1 - ratio));
    }

    // Preserve the reading position across viewport or margin changes.
    public void RestoreFocus(ReaderGeometry previous)
    {
        if (previous.Zoom == 1 && previous.Height <= previous._viewportHeight) return;
        Zoom = previous.Zoom;
        var x = (previous._viewportWidth / 2 - previous.Left) / previous.Width;
        var y = (previous._viewportHeight / 2 - previous.Top) / previous.Height;
        Left = Offset(_viewportWidth / 2 - Width * x, _viewportWidth - Width);
        Top = Offset(_viewportHeight / 2 - Height * y, _viewportHeight - Height);
    }

    public void Pan(float dx, float dy)
    {
        Left = Offset(Left + dx, _viewportWidth - Width);
        Top = Offset(Top + dy, _viewportHeight - Height);
    }

    private static float Offset(float proposed, float free) =>
        free >= 0 ? free / 2 : Math.Clamp(proposed, free, 0);
}
