namespace Paperleap.Mobile;

// Only direct turns carry an origin. A second request may have skipped the
// first page before it was ready, in which case the visible origin differs.
internal readonly record struct PageTurn(int From, bool Vertical)
{
    public const int RapidTurnMilliseconds = 150;

    public bool CanAnimate(int displayedAnchor, long sinceLastTurn) =>
        From == displayedAnchor && sinceLastTurn >= RapidTurnMilliseconds;

    public PageSlide SlideTo(int target, bool rtl, float viewport, float density,
        ReaderGeometry previous, ReaderGeometry next, float drag)
    {
        var extent = Vertical ? Math.Max(previous.Height, next.Height) : Math.Max(previous.Width, next.Width);
        var distance = PageSlide.StripSize(extent, viewport, density);
        if ((target > From) != (!Vertical && rtl)) distance = -distance;
        return new PageSlide(Vertical, drag * distance > 0 ? drag : 0, distance);
    }
}

internal sealed class PageSlide(bool vertical, float from, float distance = 0)
{
    private long _start = -1, _last, _elapsed;
    private float _progress;

    public bool Vertical => vertical;
    public float Strip => Math.Abs(distance);
    public float Offset => from + (distance - from) * _progress;
    public float Incoming => Offset - distance;

    public static float StripSize(float extent, float viewport, float density) =>
        Math.Min(viewport, extent + 28 * density);

    // While only the current spread is available, resist long pulls so it
    // cannot disappear off screen waiting for a network response.
    public static float DragOffset(float movement, float slop, float extent)
    {
        var amount = Math.Max(0, Math.Abs(movement) - slop);
        return MathF.CopySign(amount / (1 + amount * 3 / extent), movement);
    }

    // Match the desktop reader's easing and frame budget. Start on the first
    // draw, limit a slow frame to 20 ms, and never run more than 40 ms late.
    public bool Advance(long now)
    {
        if (_start < 0) _start = _last = now;
        if (now > _last)
        {
            _elapsed = Math.Max(_elapsed + Math.Min(now - _last, 20), now - _start - 40);
            _last = now;
        }
        var t = Math.Min(1, _elapsed / (distance == 0 ? 110f : 180f));
        _progress = t * t * (3 - 2 * t);
        return t < 1;
    }
}
