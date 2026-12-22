using Android.Animation;
using Android.Content;
using Android.Graphics;
using Android.Views;
using Android.Views.Animations;
using Android.Widget;
using PageSlice = Paperleap.Mobile.PageImage<Paperleap.Mobile.DecodedPage>;

namespace Paperleap.Mobile;

internal sealed class ReaderSurface : View
{
    private readonly Action _toggle;
    private readonly Action<bool, bool> _turn;
    private readonly GestureDetector _taps, _edgeTaps;
    private bool _edgeGesture;
    private readonly ScaleGestureDetector _pinch;
    private readonly OverScroller _scroller;
    private readonly Paint _paint = new(PaintFlags.FilterBitmap);
    private readonly RectF _target = new();
    private readonly Rect _source = new();
    private readonly float _density;
    private readonly int _slop, _minFling, _maxFling;
    private VelocityTracker? _velocity;
    private PageSlice[] _pages = [];
    private readonly HashSet<PageSlice[]> _processing = [];
    private (PageSlice[] Pages, ReaderGeometry Layout)? _outgoing;
    private (PageSlice[] Pages, ReaderGeometry Layout)? _prevNeighbor, _nextNeighbor, _reboundNeighbor;
    private PageSlide? _slide;
    private int _anchor = -1;
    private long _lastTurn = -PageTurn.RapidTurnMilliseconds;
    private float _drag;
    private int _dragAxis; // 0 = undecided, 1 = horizontal, 2 = vertical
    private int _flingX, _flingY;
    private bool _verticalDrag, _canDrag;
    private float _margin, _portraitMargin;
    private bool _balanceEdges;
    private ReaderGeometry? _layout;
    private bool _fitWidth, _multiple, _canTurn;
    private float _startX, _startY, _lastX, _lastY;
    public bool VerticalTurns { get; set; }
    public bool RightToLeft { get; set; }
    private bool _canScroll;

    public ReaderSurface(Context context, Action toggle, Action<bool, bool> turn) : base(context)
    {
        _toggle = toggle;
        _turn = turn;
        _density = Resources!.DisplayMetrics!.Density;
        var config = ViewConfiguration.Get(context)!;
        _slop = config.ScaledTouchSlop;
        _minFling = config.ScaledMinimumFlingVelocity;
        _maxFling = config.ScaledMaximumFlingVelocity;
        _scroller = new OverScroller(context);
        _taps = new GestureDetector(context, new TapListener(this));
        _edgeTaps = new GestureDetector(context, new EdgeListener(this));
        _edgeTaps.SetOnDoubleTapListener(null);
        _pinch = new ScaleGestureDetector(context, new PinchListener(this)) { QuickScaleEnabled = false };
    }

    public void SetPages(PageSlice[] pages, bool fitWidth, int anchor = -1, PageTurn? turn = null)
    {
        var previous = _pages;
        var layout = _layout;
        var liveDrag = _drag;
        var liveVertical = _verticalDrag;
        var rebound = _outgoing == null ? _slide : null;
        ClearNeighbors();
        _pages = pages;
        SetFitWidth(fitWidth);
        if (turn is { } move && layout is { Zoom: 1 } && _layout != null)
        {
            var now = AnimationUtils.CurrentAnimationTimeMillis();
            var drag = liveDrag != 0 && liveVertical == move.Vertical
                ? liveDrag
                : rebound != null && rebound.Vertical == move.Vertical ? rebound.Offset : 0;
            if ((drag != 0 || move.CanAnimate(_anchor, now - _lastTurn)) && ValueAnimator.AreAnimatorsEnabled())
            {
                _outgoing = (previous, layout);
                _slide = move.SlideTo(anchor, RightToLeft, move.Vertical ? Height : Width,
                    _density, layout, _layout, drag);
            }
            _lastTurn = now;
        }
        _anchor = anchor;
        ReleaseIfUnused(previous);
    }

    public void SetNeighbors(PageSlice[]? previous, PageSlice[]? next)
    {
        var oldPrev = _prevNeighbor?.Pages;
        var oldNext = _nextNeighbor?.Pages;
        _prevNeighbor = previous is { Length: > 0 } && BuildLayout(previous) is { } prevLayout
            ? (previous, prevLayout) : null;
        _nextNeighbor = next is { Length: > 0 } && BuildLayout(next) is { } nextLayout
            ? (next, nextLayout) : null;
        if (_prevNeighbor == null && previous != null) ReleaseIfUnused(previous);
        if (_nextNeighbor == null && next != null) ReleaseIfUnused(next);
        if (oldPrev != null && oldPrev != previous) ReleaseIfUnused(oldPrev);
        if (oldNext != null && oldNext != next) ReleaseIfUnused(oldNext);
        if (_drag != 0) Invalidate();
    }

    private void ClearNeighbors()
    {
        var oldPrev = _prevNeighbor?.Pages;
        var oldNext = _nextNeighbor?.Pages;
        var oldRebound = _reboundNeighbor?.Pages;
        _prevNeighbor = null;
        _nextNeighbor = null;
        _reboundNeighbor = null;
        if (oldPrev != null) ReleaseIfUnused(oldPrev);
        if (oldNext != null) ReleaseIfUnused(oldNext);
        if (oldRebound != null) ReleaseIfUnused(oldRebound);
    }

    private ReaderGeometry? BuildLayout(PageSlice[] pages)
    {
        if (pages.Length == 0 || Width <= 0 || Height <= 0) return null;
        static float Aspect(PageSlice page) => (float)page.Value.Bitmap.Width / page.Value.Bitmap.Height;
        var edges = pages.Length == 1 && _balanceEdges ? pages[0].Value.Edges : default;
        return new ReaderGeometry(Width, Height, Aspect(pages[0]),
            pages.Length == 2 ? Aspect(pages[1]) : 0, 2 * _density, _fitWidth, _margin,
            _portraitMargin, edges);
    }

    private void RebuildNeighborLayouts()
    {
        if (_prevNeighbor is { } prev && BuildLayout(prev.Pages) is { } prevLayout)
            _prevNeighbor = (prev.Pages, prevLayout);
        if (_nextNeighbor is { } next && BuildLayout(next.Pages) is { } nextLayout)
            _nextNeighbor = (next.Pages, nextLayout);
    }

    // Drawing and background enhancement can finish in either order.
    private void ReleaseIfUnused(PageSlice[] pages)
    {
        if (pages != _pages && pages != _outgoing?.Pages &&
            pages != _prevNeighbor?.Pages && pages != _nextNeighbor?.Pages &&
            pages != _reboundNeighbor?.Pages && !_processing.Contains(pages))
            ReaderBuffer.Release(pages);
    }

    private void StopFling()
    {
        if (!_scroller.IsFinished) _scroller.ForceFinished(true);
    }

    private void StopSlide()
    {
        _drag = 0;
        _slide = null;
        if (_reboundNeighbor is { } reb)
        {
            _reboundNeighbor = null;
            ReleaseIfUnused(reb.Pages);
        }
        if (_outgoing is not { } old) return;
        _outgoing = null;
        ReleaseIfUnused(old.Pages);
    }

    private void ReleaseDrag()
    {
        if (_drag == 0) return;
        _reboundNeighbor = DragNeighbor(_drag, _verticalDrag);
        _slide = new PageSlide(_verticalDrag, _drag);
        _drag = 0;
        Invalidate();
    }

    private (PageSlice[] Pages, ReaderGeometry Layout)? DragNeighbor(float offset, bool vertical)
    {
        if (offset == 0) return null;
        bool forward = vertical ? offset < 0 : (offset < 0) != RightToLeft;
        return forward ? _nextNeighbor : _prevNeighbor;
    }

    public async Task<bool> EnhanceAsync(Quality quality, CancellationToken token)
    {
        var current = _pages;
        _processing.Add(current);
        bool changed = false;
        try
        {
            for (int i = 0; i < current.Length; i++)
            {
                var edges = current[i].Value.Edges;
                var output = await PageEnhancer.EnhanceAsync(current[i].Value.Bitmap, quality, token);
                if (output == null) continue;
                if (token.IsCancellationRequested || _pages != current)
                {
                    output.Dispose();
                    return false;
                }
                output.PrepareToDraw();
                current[i].Dispose();
                current[i] = new PageSlice(new DecodedPage(output, edges));
                changed = true;
                Invalidate();
            }
            return changed;
        }
        finally
        {
            _processing.Remove(current);
            ReleaseIfUnused(current);
        }
    }

    public void SetMargins(float margin, float portraitMargin, bool balanceEdges)
    {
        if (_margin == margin && _portraitMargin == portraitMargin && _balanceEdges == balanceEdges) return;
        var previous = _layout;
        _margin = margin;
        _portraitMargin = portraitMargin;
        _balanceEdges = balanceEdges;
        SetFitWidth(_fitWidth);
        if (previous != null) _layout?.RestoreFocus(previous);
    }

    public void Zoom(float factor)
    {
        StopFling();
        StopSlide();
        _layout?.ZoomAt(factor, Width / 2f, Height / 2f);
        Invalidate();
    }

    public bool Pan(float dx, float dy)
    {
        if (_layout is not { } layout) return false;
        var (x, y) = (layout.Left, layout.Top);
        layout.Pan(dx, dy);
        var moved = x != layout.Left || y != layout.Top;
        if (moved) StopSlide();
        Invalidate();
        return moved;
    }

    public void SetFitWidth(bool fitWidth)
    {
        StopFling();
        StopSlide();
        _fitWidth = fitWidth;
        _layout = BuildLayout(_pages);
        RebuildNeighborLayouts();
        Invalidate();
    }

    protected override void OnSizeChanged(int w, int h, int oldw, int oldh)
    {
        base.OnSizeChanged(w, h, oldw, oldh);
        var previous = _layout;
        SetFitWidth(_fitWidth);
        if (previous != null) _layout?.RestoreFocus(previous);
    }

    protected override void OnDetachedFromWindow()
    {
        base.OnDetachedFromWindow();
        _velocity?.Recycle();
        _velocity = null;
        StopFling();
        StopSlide();
        ClearNeighbors();
    }

    protected override void OnDraw(Canvas canvas)
    {
        base.OnDraw(canvas);
        if (_layout is not { } area) return;

        if (!_scroller.IsFinished && _scroller.ComputeScrollOffset())
        {
            int cx = _scroller.CurrX, cy = _scroller.CurrY;
            float dx = cx - _flingX, dy = cy - _flingY;
            _flingX = cx;
            _flingY = cy;
            var (x, y) = (area.Left, area.Top);
            area.Pan(dx, dy);
            if (x != area.Left || y != area.Top) PostInvalidateOnAnimation();
            else _scroller.ForceFinished(true);
        }

        if (_slide is { } slide && slide.Advance(AnimationUtils.CurrentAnimationTimeMillis()))
        {
            if (_outgoing is { } old)
            {
                DrawSpread(canvas, old.Pages, old.Layout, slide.Offset, slide.Vertical, slide.Strip);
                DrawSpread(canvas, _pages, area, slide.Incoming, slide.Vertical, slide.Strip);
            }
            else if (_reboundNeighbor is { } reb && slide.Offset != 0)
            {
                var strip = PairStrip(area, reb.Layout, slide.Vertical);
                DrawSpread(canvas, _pages, area, slide.Offset, slide.Vertical, strip);
                DrawSpread(canvas, reb.Pages, reb.Layout, slide.Offset - MathF.CopySign(strip, slide.Offset),
                    slide.Vertical, strip);
            }
            else
            {
                DrawSpread(canvas, _pages, area, slide.Offset, slide.Vertical, slide.Strip);
            }
            PostInvalidateOnAnimation();
            return;
        }
        if (_slide != null) StopSlide();

        if (_drag != 0 && DragNeighbor(_drag, _verticalDrag) is { } neighbor)
        {
            var strip = PairStrip(area, neighbor.Layout, _verticalDrag);
            DrawSpread(canvas, _pages, area, _drag, _verticalDrag, strip);
            DrawSpread(canvas, neighbor.Pages, neighbor.Layout, _drag - MathF.CopySign(strip, _drag),
                _verticalDrag, strip);
            return;
        }
        DrawSpread(canvas, _pages, area, _drag, _verticalDrag);
    }

    private float PairStrip(ReaderGeometry first, ReaderGeometry second, bool vertical)
    {
        var extent = vertical ? Math.Max(first.Height, second.Height) : Math.Max(first.Width, second.Width);
        return PageSlide.StripSize(extent, vertical ? Height : Width, _density);
    }

    private void DrawSpread(Canvas canvas, PageSlice[] pages, ReaderGeometry area, float offset, bool vertical,
        float strip = 0)
    {
        if (offset != 0)
        {
            canvas.Save();
            if (strip == 0)
                strip = PageSlide.StripSize(vertical ? area.Height : area.Width, vertical ? Height : Width, _density);
            var x = vertical ? 0 : (Width - strip) / 2;
            var y = vertical ? (Height - strip) / 2 : 0;
            canvas.ClipRect(x, y, Width - x, Height - y);
            canvas.Translate(vertical ? 0 : offset, vertical ? offset : 0);
            if (vertical && area.Height > Height) canvas.ClipRect(0, 0, Width, Height);
        }
        _target.Set(area.Left, area.Top, area.Left + area.FirstWidth, area.Top + area.Height);
        var first = pages[0].Value.Bitmap;
        if (area.Edges != default)
        {
            _source.Set((int)MathF.Round(first.Width * area.Edges.Left), 0,
                first.Width - (int)MathF.Round(first.Width * area.Edges.Right), first.Height);
            canvas.DrawBitmap(first, _source, _target, _paint);
        }
        else canvas.DrawBitmap(first, null, _target, _paint);
        if (pages.Length == 2)
        {
            _target.Set(area.SecondLeft, area.Top, area.SecondLeft + area.SecondWidth, area.Top + area.Height);
            canvas.DrawBitmap(pages[1].Value.Bitmap, null, _target, _paint);
        }
        if (offset != 0) canvas.Restore();
    }

    public override bool OnTouchEvent(MotionEvent? e)
    {
        if (e == null) return false;
        if (e.ActionMasked is MotionEventActions.Down or MotionEventActions.PointerDown)
        {
            StopFling();
            if (_slide != null || _drag != 0)
            {
                StopSlide();
                Invalidate();
            }
        }
        var x = e.GetX();
        var y = e.GetY();
        // Choose once per gesture. At normal zoom an edge tap turns on release,
        // so rapid taps don't wait for double-tap confirmation or trigger zoom.
        if (e.ActionMasked == MotionEventActions.Down)
            _edgeGesture = _layout is not { Zoom: > 1 } && (x < Width / 3f || x > Width * 2 / 3f);
        _pinch.OnTouchEvent(e);
        (_edgeGesture ? _edgeTaps : _taps).OnTouchEvent(e);
        var dx = x - _startX;
        var dy = y - _startY;
        switch (e.ActionMasked)
        {
            case MotionEventActions.Down:
                _velocity?.Recycle();
                _velocity = VelocityTracker.Obtain();
                _velocity?.AddMovement(e);
                _startX = _lastX = x;
                _startY = _lastY = y;
                _dragAxis = 0;
                _multiple = false;
                _canTurn = _layout is not { Zoom: > 1 };
                _canDrag = _canTurn && ValueAnimator.AreAnimatorsEnabled();
                _canScroll = _layout?.Height > Height + 1;
                break;
            case MotionEventActions.PointerDown:
                _multiple = true;
                break;
            case MotionEventActions.Move when !_multiple && _layout != null:
                _velocity?.AddMovement(e);
                if (_slide != null) StopSlide();
                if (_dragAxis == 0 && (Math.Abs(dx) > _slop || Math.Abs(dy) > _slop))
                    _dragAxis = Math.Abs(dy) > Math.Abs(dx) ? 2 : 1;
                _verticalDrag = _dragAxis == 2 || (_dragAxis == 0 && Math.Abs(dy) > Math.Abs(dx));
                var previousDrag = _drag;
                if (_canDrag && _dragAxis != 0 && (!_verticalDrag || (VerticalTurns && !_canScroll)))
                {
                    var movement = _verticalDrag ? dy : dx;
                    var raw = MathF.CopySign(Math.Max(0, Math.Abs(movement) - _slop), movement);
                    if (raw != 0 && DragNeighbor(raw, _verticalDrag) is { } neighbor)
                    {
                        var strip = PairStrip(_layout, neighbor.Layout, _verticalDrag);
                        _drag = Math.Clamp(raw, -strip, strip);
                    }
                    else
                    {
                        _drag = PageSlide.DragOffset(movement, _slop, _verticalDrag ? _layout.Height : _layout.Width);
                    }
                }
                else
                {
                    _drag = 0;
                }

                var moved = _drag != previousDrag;
                if (_drag == 0)
                {
                    var (lx, ly) = (_layout.Left, _layout.Top);
                    _layout.Pan(x - _lastX, y - _lastY);
                    moved |= lx != _layout.Left || ly != _layout.Top;
                }
                _lastX = x;
                _lastY = y;
                if (moved) Invalidate();
                break;
            case MotionEventActions.Up:
                float vx = 0, vy = 0;
                if (_velocity != null)
                {
                    _velocity.AddMovement(e);
                    _velocity.ComputeCurrentVelocity(1000, _maxFling);
                    vx = _velocity.XVelocity;
                    vy = _velocity.YVelocity;
                    _velocity.Recycle();
                    _velocity = null;
                }
                if (!_multiple && _canTurn)
                {
                    var turnVelocity = Math.Max(_minFling, 600 * _density);
                    var horizontalTurn = (_dragAxis == 1 || (_dragAxis == 0 && Math.Abs(dx) > Math.Abs(dy))) &&
                        (Math.Abs(dx) > Math.Min(Width / 4f, 46 * _density) ||
                         (Math.Abs(dx) > _slop && Math.Abs(vx) > turnVelocity && dx * vx > 0));
                    var verticalTurn = VerticalTurns && !_canScroll &&
                        (_dragAxis == 2 || (_dragAxis == 0 && Math.Abs(dy) > Math.Abs(dx))) &&
                        (Math.Abs(dy) > 52 * _density ||
                         (Math.Abs(dy) > _slop && Math.Abs(vy) > turnVelocity && dy * vy > 0));
                    if (horizontalTurn)
                        _turn(dx < 0, false);
                    else if (verticalTurn)
                        _turn((dy < 0) != RightToLeft, true);

                    // If _turn delivered synchronously, SetPages already consumed _drag into PageSlide.
                    // Otherwise rebound smoothly while waiting for the network or at chapter boundary.
                    if (_drag != 0) ReleaseDrag();
                }
                else if (!_multiple && _layout != null && _drag == 0 &&
                         (_layout.Zoom > 1 || _canScroll) &&
                         (Math.Abs(vx) > _minFling || Math.Abs(vy) > _minFling))
                {
                    _flingX = _flingY = 0;
                    _scroller.ForceFinished(true);
                    _scroller.Fling(0, 0, (int)vx, (int)vy, int.MinValue, int.MaxValue, int.MinValue, int.MaxValue);
                    PostInvalidateOnAnimation();
                }
                else
                {
                    ReleaseDrag();
                }
                break;
            case MotionEventActions.Cancel:
                _velocity?.Recycle();
                _velocity = null;
                ReleaseDrag();
                break;
        }
        return true;
    }

    private sealed class EdgeListener(ReaderSurface surface) : GestureDetector.SimpleOnGestureListener
    {
        public override bool OnDown(MotionEvent e) => true;

        public override bool OnSingleTapUp(MotionEvent e)
        {
            surface._turn(e.GetX() > surface.Width / 2f, false);
            return true;
        }
    }

    private sealed class TapListener(ReaderSurface surface) : GestureDetector.SimpleOnGestureListener
    {
        public override bool OnDown(MotionEvent e) => true;

        public override bool OnSingleTapConfirmed(MotionEvent e)
        {
            var x = e.GetX();
            if (x < surface.Width / 3f || x > surface.Width * 2 / 3f)
                surface._turn(x > surface.Width / 2f, false);
            else
                surface._toggle();
            return true;
        }

        public override bool OnDoubleTap(MotionEvent e)
        {
            if (surface._layout is not { } area) return true;
            surface.StopFling();
            area.ZoomAt(area.Zoom > 1 ? 1 / area.Zoom : 2, e.GetX(), e.GetY());
            surface.Invalidate();
            return true;
        }
    }

    private sealed class PinchListener(ReaderSurface surface) : ScaleGestureDetector.SimpleOnScaleGestureListener
    {
        public override bool OnScale(ScaleGestureDetector detector)
        {
            surface.StopFling();
            surface.StopSlide();
            surface._layout?.ZoomAt(detector.ScaleFactor, detector.FocusX, detector.FocusY);
            surface.Invalidate();
            return true;
        }
    }
}
