using Android.Animation;
using Android.Content;
using Android.Graphics;
using Android.Views;
using Android.Views.Animations;
using PageBitmap = Paperleap.Mobile.PageImage<Android.Graphics.Bitmap>;

namespace Paperleap.Mobile;

internal sealed class ReaderSurface : View
{
    private readonly Action _toggle;
    private readonly Action<bool, bool> _turn;
    private readonly GestureDetector _taps, _edgeTaps;
    private bool _edgeGesture;
    private readonly ScaleGestureDetector _pinch;
    private readonly Paint _paint = new(PaintFlags.FilterBitmap);
    private readonly RectF _target = new();
    private readonly float _density;
    private readonly int _slop;
    private PageBitmap[] _pages = [];
    private readonly HashSet<PageBitmap[]> _processing = [];
    private (PageBitmap[] Pages, ReaderGeometry Layout)? _outgoing;
    private PageSlide? _slide;
    private int _anchor = -1;
    private long _lastTurn = -PageTurn.RapidTurnMilliseconds;
    private float _drag;
    private bool _verticalDrag, _canDrag;
    private float _margin;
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
        _slop = ViewConfiguration.Get(context)!.ScaledTouchSlop;
        _taps = new GestureDetector(context, new TapListener(this));
        _edgeTaps = new GestureDetector(context, new EdgeListener(this));
        _edgeTaps.SetOnDoubleTapListener(null);
        _pinch = new ScaleGestureDetector(context, new PinchListener(this)) { QuickScaleEnabled = false };
    }

    public void SetPages(PageBitmap[] pages, bool fitWidth, int anchor = -1, PageTurn? turn = null)
    {
        var previous = _pages;
        var layout = _layout;
        var rebound = _outgoing == null ? _slide : null;
        _pages = pages;
        SetFitWidth(fitWidth);
        if (turn is { } move && layout is { Zoom: 1 } && _layout != null)
        {
            var now = AnimationUtils.CurrentAnimationTimeMillis();
            if (move.CanAnimate(_anchor, now - _lastTurn) && ValueAnimator.AreAnimatorsEnabled())
            {
                _outgoing = (previous, layout);
                var drag = rebound != null && rebound.Vertical == move.Vertical ? rebound.Offset : 0;
                _slide = move.SlideTo(anchor, RightToLeft, move.Vertical ? Height : Width,
                    _density, layout, _layout, drag);
            }
            _lastTurn = now;
        }
        _anchor = anchor;
        ReleaseIfUnused(previous);
    }

    // Drawing and background enhancement can finish in either order.
    private void ReleaseIfUnused(PageBitmap[] pages)
    {
        if (pages != _pages && pages != _outgoing?.Pages && !_processing.Contains(pages))
            ReaderBuffer.Release(pages);
    }

    private void StopSlide()
    {
        _drag = 0;
        _slide = null;
        if (_outgoing is not { } old) return;
        _outgoing = null;
        ReleaseIfUnused(old.Pages);
    }

    private void ReleaseDrag()
    {
        if (_drag == 0) return;
        _slide = new PageSlide(_verticalDrag, _drag);
        _drag = 0;
        Invalidate();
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
                var output = await PageEnhancer.EnhanceAsync(current[i].Value, quality, token);
                if (output == null) continue;
                if (token.IsCancellationRequested || _pages != current)
                {
                    output.Dispose();
                    return false;
                }
                current[i].Dispose();
                current[i] = new PageBitmap(output);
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

    public void SetMargin(float margin)
    {
        if (_margin == margin) return;
        var previous = _layout;
        _margin = margin;
        SetFitWidth(_fitWidth);
        if (previous != null) _layout?.RestoreFocus(previous);
    }

    public void Zoom(float factor)
    {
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
        StopSlide();
        _fitWidth = fitWidth;
        _layout = null;
        if (_pages.Length > 0 && Width > 0 && Height > 0)
        {
            static float Aspect(PageBitmap page) => (float)page.Value.Width / page.Value.Height;
            _layout = new ReaderGeometry(Width, Height, Aspect(_pages[0]),
                _pages.Length == 2 ? Aspect(_pages[1]) : 0, 2 * _density, fitWidth, _margin);
        }
        Invalidate();
    }

    protected override void OnSizeChanged(int w, int h, int oldw, int oldh)
    {
        base.OnSizeChanged(w, h, oldw, oldh);
        var previous = _layout;
        SetFitWidth(_fitWidth);
        if (previous != null) _layout?.RestoreFocus(previous);
    }

    protected override void OnDraw(Canvas canvas)
    {
        base.OnDraw(canvas);
        if (_layout is not { } area) return;
        if (_slide is { } slide && slide.Advance(AnimationUtils.CurrentAnimationTimeMillis()))
        {
            if (_outgoing is { } old)
                DrawSpread(canvas, old.Pages, old.Layout, slide.Offset, slide.Vertical, slide.Strip);
            DrawSpread(canvas, _pages, area, slide.Incoming, slide.Vertical, slide.Strip);
            PostInvalidateOnAnimation();
            return;
        }
        if (_slide != null) StopSlide();
        DrawSpread(canvas, _pages, area, _drag, _verticalDrag);
    }

    private void DrawSpread(Canvas canvas, PageBitmap[] pages, ReaderGeometry area, float offset, bool vertical,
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
        canvas.DrawBitmap(pages[0].Value, null, _target, _paint);
        if (pages.Length == 2)
        {
            _target.Set(area.SecondLeft, area.Top, area.SecondLeft + area.SecondWidth, area.Top + area.Height);
            canvas.DrawBitmap(pages[1].Value, null, _target, _paint);
        }
        if (offset != 0) canvas.Restore();
    }

    public override bool OnTouchEvent(MotionEvent? e)
    {
        if (e == null) return false;
        if (e.ActionMasked is MotionEventActions.Down or MotionEventActions.PointerDown)
        {
            StopSlide();
            Invalidate();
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
                _startX = _lastX = x;
                _startY = _lastY = y;
                _multiple = false;
                _canTurn = _layout is not { Zoom: > 1 };
                _canDrag = _canTurn && ValueAnimator.AreAnimatorsEnabled();
                _canScroll = _layout?.Height > Height + 1;
                break;
            case MotionEventActions.PointerDown:
                _multiple = true;
                break;
            case MotionEventActions.Move when !_multiple && _layout != null:
                if (_slide != null) StopSlide();
                _verticalDrag = Math.Abs(dy) > Math.Abs(dx);
                _drag = _canDrag && (!_verticalDrag || (VerticalTurns && !_canScroll))
                    ? PageSlide.DragOffset(_verticalDrag ? dy : dx, _slop, _verticalDrag ? _layout.Height : _layout.Width)
                    : 0;
                if (_drag == 0) _layout.Pan(x - _lastX, y - _lastY);
                _lastX = x;
                _lastY = y;
                Invalidate();
                break;
            case MotionEventActions.Up when !_multiple && _canTurn:
                ReleaseDrag();
                if (Math.Abs(dx) > Math.Min(Width / 4f, 46 * _density) && Math.Abs(dx) > Math.Abs(dy))
                    _turn(dx < 0, false);
                else if (VerticalTurns && !_canScroll && Math.Abs(dy) > 52 * _density && Math.Abs(dy) > Math.Abs(dx))
                    _turn((dy < 0) != RightToLeft, true);
                break;
            case MotionEventActions.Cancel:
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
            area.ZoomAt(area.Zoom > 1 ? 1 / area.Zoom : 2, e.GetX(), e.GetY());
            surface.Invalidate();
            return true;
        }
    }

    private sealed class PinchListener(ReaderSurface surface) : ScaleGestureDetector.SimpleOnScaleGestureListener
    {
        public override bool OnScale(ScaleGestureDetector detector)
        {
            surface.StopSlide();
            surface._layout?.ZoomAt(detector.ScaleFactor, detector.FocusX, detector.FocusY);
            surface.Invalidate();
            return true;
        }
    }
}
