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
    private float Width => Zoom * (_first + _gap + _second);

    public ReaderGeometry(float width, float height, float firstAspect, float secondAspect, float gap, bool fitWidth,
        float margin = 0)
    {
        _viewportWidth = width;
        _viewportHeight = height;
        var inset = fitWidth ? 0 : Math.Min(width / 4, height * Math.Clamp(margin, 0, .15f));
        _gap = secondAspect == 0 ? 0 : Math.Min(gap, width / 2);
        var fullWidthHeight = (width - 2 * inset - _gap) / (firstAspect + secondAspect);
        _height = fitWidth ? fullWidthHeight : Math.Min(height - 2 * inset, fullWidthHeight);
        _first = _height * firstAspect;
        _second = _height * secondAspect;
        Pan(0, 0);
    }

    public void ZoomAt(float factor, float x, float y)
    {
        var previous = Zoom;
        Zoom = Math.Clamp(Zoom * factor, 1, 5);
        var ratio = Zoom / previous;
        Pan((x - Left) * (1 - ratio), (y - Top) * (1 - ratio));
    }

    // Toggling the controls changes the viewport. Preserve the part of the
    // picture under the reader's eyes, including on a tall fit-width page.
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
