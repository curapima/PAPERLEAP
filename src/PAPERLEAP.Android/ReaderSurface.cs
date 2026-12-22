using Android.Content;
using Android.Graphics;
using Android.Views;

namespace Paperleap.Mobile;

internal sealed class ReaderSurface : View
{
    private readonly Action _toggle;
    private readonly Action<bool> _turn;
    private readonly GestureDetector _taps;
    private readonly ScaleGestureDetector _pinch;
    private readonly Paint _paint = new(PaintFlags.FilterBitmap);
    private readonly RectF _target = new();
    private readonly float _density;
    private Bitmap[] _pages = [];
    private readonly HashSet<Bitmap[]> _processing = [];
    private float _margin;
    private ReaderGeometry? _layout;
    private bool _fitWidth, _multiple, _canTurn;
    private float _startX, _startY, _lastX, _lastY;
    public bool VerticalTurns { get; set; }
    public bool RightToLeft { get; set; }
    private bool _canScroll;

    public ReaderSurface(Context context, Action toggle, Action<bool> turn) : base(context)
    {
        _toggle = toggle;
        _turn = turn;
        _density = Resources!.DisplayMetrics!.Density;
        _taps = new GestureDetector(context, new TapListener(this));
        _pinch = new ScaleGestureDetector(context, new PinchListener(this)) { QuickScaleEnabled = false };
    }

    public void SetPages(Bitmap[] pages, bool fitWidth)
    {
        if (!_processing.Contains(_pages)) ReaderBuffer.Release(_pages);
        _pages = pages;
        SetFitWidth(fitWidth);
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
                var output = await PageEnhancer.EnhanceAsync(current[i], quality, token);
                if (output == null) continue;
                if (token.IsCancellationRequested || _pages != current)
                {
                    output.Dispose();
                    return false;
                }
                current[i].Dispose();
                current[i] = output;
                changed = true;
                Invalidate();
            }
            return changed;
        }
        finally
        {
            _processing.Remove(current);
            if (_pages != current) ReaderBuffer.Release(current);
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
        _layout?.ZoomAt(factor, Width / 2f, Height / 2f);
        Invalidate();
    }

    public bool Pan(float dx, float dy)
    {
        if (_layout is not { } layout) return false;
        var (x, y) = (layout.Left, layout.Top);
        layout.Pan(dx, dy);
        Invalidate();
        return x != layout.Left || y != layout.Top;
    }

    public void SetFitWidth(bool fitWidth)
    {
        _fitWidth = fitWidth;
        _layout = null;
        if (_pages.Length > 0 && Width > 0 && Height > 0)
        {
            static float Aspect(Bitmap page) => (float)page.Width / page.Height;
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
        _target.Set(area.Left, area.Top, area.Left + area.FirstWidth, area.Top + area.Height);
        canvas.DrawBitmap(_pages[0], null, _target, _paint);
        if (_pages.Length == 2)
        {
            _target.Set(area.SecondLeft, area.Top, area.SecondLeft + area.SecondWidth, area.Top + area.Height);
            canvas.DrawBitmap(_pages[1], null, _target, _paint);
        }
    }

    public override bool OnTouchEvent(MotionEvent? e)
    {
        if (e == null) return false;
        _pinch.OnTouchEvent(e);
        _taps.OnTouchEvent(e);
        var x = e.GetX();
        var y = e.GetY();
        switch (e.ActionMasked)
        {
            case MotionEventActions.Down:
                _startX = _lastX = x;
                _startY = _lastY = y;
                _multiple = false;
                _canTurn = _layout is not { Zoom: > 1 };
                _canScroll = _layout?.Height > Height + 1;
                break;
            case MotionEventActions.PointerDown:
                _multiple = true;
                break;
            case MotionEventActions.Move when !_multiple && _layout != null:
                _layout.Pan(x - _lastX, y - _lastY);
                _lastX = x;
                _lastY = y;
                Invalidate();
                break;
            case MotionEventActions.Up when !_multiple && _canTurn:
                var dx = x - _startX;
                var dy = y - _startY;
                if (Math.Abs(dx) > Math.Min(Width / 4f, 46 * _density) && Math.Abs(dx) > Math.Abs(y - _startY))
                    _turn(dx < 0);
                else if (VerticalTurns && !_canScroll && Math.Abs(dy) > 52 * _density && Math.Abs(dy) > Math.Abs(dx))
                    _turn((dy < 0) != RightToLeft);
                break;
        }
        return true;
    }

    private sealed class TapListener(ReaderSurface surface) : GestureDetector.SimpleOnGestureListener
    {
        public override bool OnDown(MotionEvent e) => true;

        public override bool OnSingleTapConfirmed(MotionEvent e)
        {
            var x = e.GetX();
            if (x < surface.Width / 3f || x > surface.Width * 2 / 3f)
                surface._turn(x > surface.Width / 2f);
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
            surface._layout?.ZoomAt(detector.ScaleFactor, detector.FocusX, detector.FocusY);
            surface.Invalidate();
            return true;
        }
    }
}
