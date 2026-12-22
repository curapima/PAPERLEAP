using Android.Content;
using Android.Graphics;
using Android.Graphics.Drawables;
using Android.Text;
using Android.Views;
using PAPERLEAP.Domain;
using ColorStateList = Android.Content.Res.ColorStateList;

namespace Paperleap.Mobile;

internal sealed partial class ReaderView : FrameLayout
{
    private const int Fill = ViewGroup.LayoutParams.MatchParent;
    private const int Wrap = ViewGroup.LayoutParams.WrapContent;
    private static readonly Color Accent = Color.Rgb(255, 169, 188);
    private static readonly Color Bar = Color.Argb(241, 30, 26, 37);
    private readonly ReaderSurface _surface;
    private readonly ReaderBuffer _buffer;
    private readonly Action<int> _onProgress;
    private readonly ReadingOrder? _order;
    private readonly ISharedPreferences _prefs;
    private readonly LinearLayout _top, _bottom;
    private readonly TextView _mode, _direction, _cover, _fit, _counter, _status;
    private readonly SeekBar _seek;
    private readonly int _count;
    private CancellationTokenSource? _request;
    private int _page, _layout, _viewportWidth, _viewportHeight, _neighborPosted;
    private bool _rtl, _singleCover, _fitWidth, _closed, _seeking, _backward, _controlsDirty;

    private int ViewportWidth => Width > 0 ? Width : _viewportWidth;
    private int ViewportHeight => Height > 0 ? Height : _viewportHeight;

    private ReaderMode Mode => _layout == 2 || (_layout == 0 && ViewportWidth > ViewportHeight)
        ? ReaderMode.DoublePage : ReaderMode.SinglePage;

    public ReaderView(Activity activity, IBook book, string title, int startIndex, Action<int> onProgress,
        Action onBack, ReadingOrder? order, int initialWidth = 0, int initialHeight = 0) : base(activity)
    {
        _count = book.Count;
        _page = Math.Clamp(startIndex, 0, Math.Max(0, _count - 1));
        _viewportWidth = initialWidth;
        _viewportHeight = initialHeight;
        _buffer = new ReaderBuffer(book);
        _buffer.NeighborReady += ScheduleNeighborRefresh;
        _onProgress = onProgress;
        _order = order;
        _backward = order?.StartBackward == true;
        _prefs = activity.GetSharedPreferences("reading", FileCreationMode.Private)!;
        _layout = _prefs.GetInt("layout", 0);
        _rtl = _prefs.GetBoolean("rtl", true);
        _singleCover = _prefs.GetBoolean("cover", true);
        _fitWidth = _prefs.GetBoolean("fitWidth", false);

        KeepScreenOn = true;
        SetBackgroundColor(Color.Rgb(13, 11, 17));
        _surface = new ReaderSurface(activity, ShowControls, Turn);
        LoadOptions();
        // Both bars overlay the full reading viewport. Toggling them must never
        // resize the page or change the focus of a zoomed or scrolled spread.
        AddView(_surface, Fill, Fill);

        _status = Label("", 14, Accent);
        _status.Background = Rounded(Bar, 16);
        _status.SetPadding(Dp(20), Dp(14), Dp(20), Dp(14));
        _status.Click += (_, _) => Show(_page);
        _status.Visibility = ViewStates.Gone;
        AddView(_status, new LayoutParams(Wrap, Wrap, GravityFlags.Center));

        _top = new LinearLayout(activity) { Clickable = true };
        _top.SetBackgroundColor(Bar);
        _top.SetPadding(Dp(4), Dp(4), Dp(8), Dp(4));
        _top.AddView(Button("‹  返回", onBack), new LinearLayout.LayoutParams(Dp(74), Dp(48)));
        var heading = Label(title, 16, Color.White);
        heading.SetSingleLine(true);
        heading.Ellipsize = TextUtils.TruncateAt.End;
        heading.Gravity = GravityFlags.CenterVertical;
        heading.SetPadding(Dp(8), 0, Dp(8), 0);
        _top.AddView(heading, new LinearLayout.LayoutParams(0, Dp(48), 1));
        if (order != null)
            _top.AddView(Button("目录", DirectoryDialog), new LinearLayout.LayoutParams(Dp(56), Dp(48)));
        _settings = Button("设置", Settings);
        _top.AddView(_settings, new LinearLayout.LayoutParams(Dp(60), Dp(48)));
        AddView(_top, new LayoutParams(Fill, Wrap, GravityFlags.Top));

        _bottom = new LinearLayout(activity) { Orientation = Orientation.Vertical, Clickable = true };
        _bottom.SetBackgroundColor(Bar);
        _bottom.SetPadding(Dp(10), 0, Dp(10), Dp(8));
        var timeline = new LinearLayout(activity);
        var pink = ColorStateList.ValueOf(Accent);
        _counter = Label("", 14, Color.White);
        _counter.SetSingleLine();
        _counter.ContentDescription = "输入页码";
        _counter.Focusable = true;
        _counter.Click += (_, _) => Jump();
        _counter.SetMinWidth(Dp(74));
        UpdateCounter(_page);
        _counter.SetPadding(Dp(4), 0, Dp(10), 0);
        _seek = new SeekBar(activity)
        {
            Max = Math.Max(0, _count - 1),
            Enabled = _count > 1,
            ContentDescription = "跳转页码",
            ThumbTintList = pink,
            ProgressTintList = pink,
            ProgressBackgroundTintList = ColorStateList.ValueOf(Color.Rgb(88, 76, 97))
        };
        _seek.StartTrackingTouch += (_, _) => _seeking = true;
        _seek.ProgressChanged += (_, args) =>
        {
            if (!args.FromUser) return;
            if (_seeking) UpdateCounter(args.Progress);
            else Show(args.Progress);
        };
        _seek.StopTrackingTouch += (_, _) =>
        {
            _seeking = false;
            Show(_seek.Progress);
        };
        timeline.AddView(_seek, new LinearLayout.LayoutParams(0, Dp(48), 1));
        timeline.AddView(_counter, new LinearLayout.LayoutParams(Wrap, Dp(48)));
        _bottom.AddView(timeline);

        var options = new LinearLayout(activity);
        _mode = Button("", () =>
        {
            _layout = (_layout + 1) % 3;
            _prefs.Edit()!.PutInt("layout", _layout)!.Apply();
            RefreshLayout();
        });
        _direction = Button("", () =>
        {
            _rtl = !_rtl;
            _prefs.Edit()!.PutBoolean("rtl", _rtl)!.Apply();
            RefreshLayout();
        });
        _cover = Button("", () =>
        {
            _singleCover = !_singleCover;
            _prefs.Edit()!.PutBoolean("cover", _singleCover)!.Apply();
            RefreshLayout();
        });
        _fit = Button("", () =>
        {
            _fitWidth = !_fitWidth;
            _prefs.Edit()!.PutBoolean("fitWidth", _fitWidth)!.Apply();
            _surface.SetFitWidth(_fitWidth);
            UpdateOptions();
        });
        foreach (var button in new[] { _mode, _direction, _cover, _fit })
            options.AddView(button, new LinearLayout.LayoutParams(0, Dp(48), 1));
        _bottom.AddView(options);
        AddView(_bottom, new LayoutParams(Fill, Wrap, GravityFlags.Bottom));

        // Kick off loading immediately when viewport size is already known instead of
        // waiting for the first Android measure/layout + Post() cycle.
        if (_viewportWidth > 0 && _viewportHeight > 0)
        {
            UpdateOptions();
            Show(_page);
        }
    }

    private int Dp(int value) => (int)Math.Round(value * Resources!.DisplayMetrics!.Density);

    private GradientDrawable Rounded(Color color, int radius)
    {
        var shape = new GradientDrawable();
        shape.SetCornerRadius(Dp(radius));
        shape.SetColor(color);
        return shape;
    }

    private TextView Label(string text, int size, Color color)
    {
        var label = new TextView(Context) { Text = text, TextSize = size, Gravity = GravityFlags.Center };
        label.SetTextColor(color);
        return label;
    }

    private TextView Button(string text, Action click)
    {
        var label = Label(text, 14, Accent);
        label.Focusable = true;
        label.Background = new RippleDrawable(ColorStateList.ValueOf(Color.Argb(50, 255, 169, 188))!,
            null, Rounded(Color.White, 14));
        label.Click += (_, _) => { if (!_closed) click(); };
        return label;
    }

    private void UpdateOptions()
    {
        _mode.Text = _layout switch { 1 => "单页", 2 => "双页", _ => "自动" };
        _direction.Text = _rtl ? "右至左" : "左至右";
        _surface.RightToLeft = _rtl;
        _cover.Text = _singleCover ? "独立封面" : "合并封面";
        _fit.Text = _fitWidth ? "适宽" : "整页";
        _cover.Enabled = Mode == ReaderMode.DoublePage;
        _cover.Alpha = _cover.Enabled ? 1f : 0.42f;
        _seek.LayoutDirection = _rtl ? LayoutDirection.Rtl : LayoutDirection.Ltr;
    }

    private void ShowControls()
    {
        if (_closed) return;
        SetControls(_top.Visibility != ViewStates.Visible);
    }

    private void SetControls(bool visible)
    {
        if (visible && _controlsDirty)
        {
            _controlsDirty = false;
            _seek.Progress = _page;
            UpdateCounter(_page);
        }
        _top.Visibility = _bottom.Visibility = visible ? ViewStates.Visible : ViewStates.Invisible;
    }

    protected override void OnSizeChanged(int w, int h, int oldw, int oldh)
    {
        base.OnSizeChanged(w, h, oldw, oldh);
        if (w <= 0 || h <= 0) return;
        bool changed = w != _viewportWidth || h != _viewportHeight;
        _viewportWidth = w;
        _viewportHeight = h;
        // Let both bars finish layout before changing the counter and slider direction.
        if (changed) Post(RefreshLayout);
        else Post(() =>
        {
            if (_closed) return;
            UpdateOptions();
            RefreshNeighbors();
        });
    }

    private void RefreshLayout()
    {
        if (_closed) return;
        UpdateOptions();
        Show(_page);
    }

    private PageSpread Spread(int page) => SpreadPlanner.Create(page, _count, Mode, _rtl, _singleCover);

    private void ScheduleNeighborRefresh()
    {
        if (_closed || Interlocked.Exchange(ref _neighborPosted, 1) != 0) return;
        Post(RefreshNeighbors);
    }

    private void RefreshNeighbors()
    {
        Volatile.Write(ref _neighborPosted, 0);
        if (_closed || _count == 0 || ViewportWidth <= 0 || ViewportHeight <= 0) return;
        var current = Spread(_page);
        var prevAnchor = SpreadPlanner.PreviousAnchor(_page, Mode, _singleCover);
        var nextAnchor = SpreadPlanner.NextAnchor(_page, _count, Mode, _singleCover);
        PageImage<DecodedPage>[]? prev = null, next = null;
        if (prevAnchor != current.AnchorPage &&
            _buffer.TryPeek(Spread(prevAnchor), ViewportWidth, ViewportHeight, out var prevPages))
            prev = prevPages;
        if (nextAnchor != current.AnchorPage &&
            _buffer.TryPeek(Spread(nextAnchor), ViewportWidth, ViewportHeight, out var nextPages))
            next = nextPages;
        _surface.SetNeighbors(prev, next);
    }

    private void UpdateCounter(int page)
    {
        var spread = Spread(page);
        var start = spread.AnchorPage + 1;
        _counter.Text = spread.VisualPages.Count == 2 ? $"{start}–{start + 1} / {_count}" : $"{start} / {_count}";
    }

    private void Turn(bool towardRight, bool vertical = false)
    {
        if (_closed || _count == 0) return;
        var forward = towardRight != _rtl;
        var page = forward
            ? SpreadPlanner.NextAnchor(_page, _count, Mode, _singleCover)
            : SpreadPlanner.PreviousAnchor(_page, Mode, _singleCover);
        var anchor = Spread(_page).AnchorPage;
        if (page != anchor) Show(page, new PageTurn(anchor, vertical));
        else if (forward && _order is { CanContinue: true }) _order.Open(_order.Position + 1);
        else if (!forward && _order?.OpenPrevious is { } previous) previous();
        else if (forward && _order is { HasNext: true })
            Toast.MakeText(Context, "下一章尚未下载，可从目录选择已下载章节。", ToastLength.Short)?.Show();
        else Toast.MakeText(Context, forward ? "已到最后一页" : "已到第一页", ToastLength.Short)?.Show();
    }

    private void DirectoryDialog()
    {
        if (_order is not { } order) return;
        var dialog = new AlertDialog.Builder(Context!).SetTitle($"目录 · 共 {order.Titles.Length} {order.Unit}")!
            .SetSingleChoiceItems(order.Titles, order.Position, (sender, args) =>
            {
                ((AlertDialog)sender!).Dismiss();
                if (!_closed && args.Which != order.Position) order.Open(args.Which);
            })!;
        if (order.CanContinue) dialog.SetPositiveButton("下一" + order.Unit, (_, _) => order.Open(order.Position + 1));
        if (order.Position > 0) dialog.SetNegativeButton("上一" + order.Unit, (_, _) => order.Open(order.Position - 1));
        dialog.SetNeutralButton("关闭", (_, _) => { })!.Show();
    }

    private void Show(int page, PageTurn? turn = null)
    {
        if (_closed) return;
        if (_count == 0)
        {
            _status.Text = "没有可阅读的页面";
            _status.Visibility = ViewStates.Visible;
            return;
        }

        // Keep the precise page while rotating, even if the spread starts one page earlier.
        if (page != _page) _backward = page < _page;
        _page = page;
        if (_bottom.Visibility == ViewStates.Visible)
        {
            _controlsDirty = false;
            _seek.Progress = page;
            UpdateCounter(page);
        }
        else
        {
            _controlsDirty = true;
        }
        _request?.Cancel();
        _request = new CancellationTokenSource();
        _ = DisplayAsync(page, _request, turn);
    }

    private async Task DisplayAsync(int page, CancellationTokenSource request, PageTurn? turn)
    {
        var token = request.Token;
        if (_status.Visibility != ViewStates.Gone) _status.Visibility = ViewStates.Gone;
        try
        {
            var width = ViewportWidth;
            var height = ViewportHeight;
            var spread = Spread(page);
            var view = new ReadingWindow(spread, Mode, _rtl, _singleCover, _backward, width, height);
            var load = _buffer.NavigateAsync(view, token);
            PageImage<DecodedPage>[] pages;
            if (load.IsCompletedSuccessfully)
            {
                pages = load.Result;
            }
            else
            {
                if (!load.IsCompleted && await Task.WhenAny(load, Task.Delay(200, token)) != load &&
                    !token.IsCancellationRequested)
                {
                    _status.Text = "加载中…";
                    _status.Enabled = false;
                    _status.Visibility = ViewStates.Visible;
                }
                pages = await load;
            }
            if (token.IsCancellationRequested)
            {
                ReaderBuffer.Release(pages);
                return;
            }
            if (_status.Visibility != ViewStates.Gone) _status.Visibility = ViewStates.Gone;
            _surface.SetPages(pages, _fitWidth, spread.AnchorPage, turn);
            RefreshNeighbors();
            _onProgress(page);
            _order?.Prefetch?.Invoke(spread.AnchorPage, view.Backward);

            var enhance = _quality != Quality.Original ? EnhanceAsync(token) : ResetSettingsLabel();
            var next = SpreadPlanner.NextAnchor(page, _count, Mode, _singleCover);
            if (!_buffer.IsOnline && next != spread.AnchorPage &&
                pages.Sum(p => p.Value.ByteCount) <= ReaderBuffer.PrefetchBytes)
            {
                // Let rapid swipes settle before starting another local render.
                try
                {
                    await Task.Delay(180, token);
                    token.ThrowIfCancellationRequested();
                    var preload = RenderRequest.For(Spread(next), width, height);
                    await _buffer.PrefetchLocalAsync(preload, token);
                }
                catch (Exception) { /* A failed prediction should never obscure a visible page. */ }
            }
            if (enhance != null) await enhance;
        }
        catch (Exception error)
        {
            if (token.IsCancellationRequested) return;
            _surface.SetPages([], _fitWidth);
            _status.Text = error switch
            {
                InvalidDataException when error.Message.Length is > 0 and <= 64 => error.Message + "\n点此重试",
                HttpRequestException => "图片请求失败，请检查网络和图源额度。\n点此重试",
                _ => "页面加载失败，点此重试"
            };
            _status.Enabled = true;
            _status.Visibility = ViewStates.Visible;
            SetControls(true);
        }
        finally
        {
            if (_request == request) _request = null;
            request.Dispose();
        }
    }

    public void Close()
    {
        if (_closed) return;
        _closed = true;
        _buffer.NeighborReady -= ScheduleNeighborRefresh;
        _request?.Cancel();
        _surface.SetPages([], false);
        PageEnhancer.Trim();
        _ = _buffer.CloseAsync();
    }
}
