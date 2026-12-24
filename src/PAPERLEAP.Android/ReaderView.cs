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
    private readonly ReaderSurface _surface;
    private readonly ReaderBuffer _buffer;
    private readonly Action<int> _onProgress;
    private readonly ReadingOrder? _order;
    private readonly ISharedPreferences _prefs;
    private readonly LinearLayout _top, _bottom;
    private readonly TextView _backBtn, _heading, _mode, _direction, _cover, _fit, _counter, _status;
    private readonly TextView? _directoryBtn;
    private readonly SeekBar _seek;
    private readonly View _optionsDivider;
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
        _surface = new ReaderSurface(activity, ShowControls, Turn);
        // Both bars overlay the full reading viewport. Toggling them must never
        // resize the page or change the focus of a zoomed or scrolled spread.
        AddView(_surface, Fill, Fill);

        _status = Label("", 13, Color.White);
        _status.SetPadding(Dp(18), Dp(10), Dp(18), Dp(10));
        _status.Click += (_, _) => Show(_page);
        _status.Visibility = ViewStates.Gone;
        AddView(_status, new LayoutParams(Wrap, Wrap, GravityFlags.Center));

        _top = new LinearLayout(activity) { Clickable = true };
        _top.SetGravity(GravityFlags.CenterVertical);
        _top.SetPadding(Dp(8), Dp(5), Dp(10), Dp(5));

        _backBtn = BarButton("‹ 返回", onBack);
        _backBtn.SetPadding(Dp(10), 0, Dp(10), 0);
        _top.AddView(_backBtn, new LinearLayout.LayoutParams(Wrap, Dp(42)));

        _heading = Label(title, 14.5f, Color.White, bold: true);
        _heading.SetSingleLine(true);
        _heading.Ellipsize = TextUtils.TruncateAt.End;
        _heading.Gravity = GravityFlags.CenterVertical;
        _heading.SetPadding(Dp(8), 0, Dp(8), 0);
        _top.AddView(_heading, new LinearLayout.LayoutParams(0, Dp(42), 1));

        if (order != null)
        {
            _directoryBtn = BarButton("目录", DirectoryDialog);
            _directoryBtn.SetPadding(Dp(12), 0, Dp(12), 0);
            _top.AddView(_directoryBtn, new LinearLayout.LayoutParams(Wrap, Dp(40)) { RightMargin = Dp(4) });
        }
        _settings = BarButton("设置", Settings);
        _settings.SetPadding(Dp(12), 0, Dp(12), 0);
        _top.AddView(_settings, new LinearLayout.LayoutParams(Wrap, Dp(40)));
        AddView(_top, new LayoutParams(Fill, Wrap, GravityFlags.Top));

        _bottom = new LinearLayout(activity) { Orientation = Orientation.Vertical, Clickable = true };
        _bottom.SetPadding(Dp(12), Dp(4), Dp(12), Dp(6));

        var timeline = new LinearLayout(activity);
        timeline.SetGravity(GravityFlags.CenterVertical);
        _counter = Label("", 12, Color.White, bold: true);
        _counter.SetSingleLine();
        _counter.ContentDescription = "输入页码";
        _counter.Focusable = true;
        _counter.Click += (_, _) => Jump();
        _counter.SetMinWidth(Dp(64));
        _counter.SetPadding(Dp(10), Dp(5), Dp(10), Dp(5));
        UpdateCounter(_page);

        _seek = new SeekBar(activity)
        {
            Max = Math.Max(0, _count - 1),
            Enabled = _count > 1,
            ContentDescription = "跳转页码"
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
        timeline.AddView(_seek, new LinearLayout.LayoutParams(0, Dp(42), 1) { RightMargin = Dp(8) });
        timeline.AddView(_counter, new LinearLayout.LayoutParams(Wrap, Dp(32)));
        _bottom.AddView(timeline, Fill, Wrap);

        _optionsDivider = new View(activity);
        _bottom.AddView(_optionsDivider, new LinearLayout.LayoutParams(Fill, Math.Max(1, Dp(1))) { TopMargin = Dp(2), BottomMargin = Dp(2) });

        var options = new LinearLayout(activity);
        _mode = BarButton("", () =>
        {
            _layout = (_layout + 1) % 3;
            _prefs.Edit()!.PutInt("layout", _layout)!.Apply();
            RefreshLayout();
        });
        _direction = BarButton("", () =>
        {
            _rtl = !_rtl;
            _prefs.Edit()!.PutBoolean("rtl", _rtl)!.Apply();
            RefreshLayout();
        });
        _cover = BarButton("", () =>
        {
            _singleCover = !_singleCover;
            _prefs.Edit()!.PutBoolean("cover", _singleCover)!.Apply();
            RefreshLayout();
        });
        _fit = BarButton("", () =>
        {
            _fitWidth = !_fitWidth;
            _prefs.Edit()!.PutBoolean("fitWidth", _fitWidth)!.Apply();
            _surface.SetFitWidth(_fitWidth);
            UpdateOptions();
        });
        foreach (var button in new[] { _mode, _direction, _cover, _fit })
            options.AddView(button, new LinearLayout.LayoutParams(0, Dp(42), 1));
        _bottom.AddView(options);
        AddView(_bottom, new LayoutParams(Fill, Wrap, GravityFlags.Bottom));

        LoadOptions();

        // Kick off loading immediately when viewport size is already known instead of
        // waiting for the first Android measure/layout + Post() cycle.
        if (_viewportWidth > 0 && _viewportHeight > 0)
        {
            UpdateOptions();
            Show(_page);
        }
    }

    private int Dp(int value) => PaperTheme.Dp(Context!, value);

    private TextView Label(string text, float size, Color color, bool bold = false)
    {
        var label = PaperTheme.Label(Context!, text, size, color, bold);
        label.Gravity = GravityFlags.Center;
        return label;
    }

    private TextView BarButton(string text, Action click)
    {
        var label = Label(text, 13f, Color.White);
        label.Focusable = true;
        label.SetSingleLine();
        label.Click += (_, _) => { if (!_closed) click(); };
        return label;
    }

    private void ApplyReaderTheme()
    {
        var palette = PaperTheme.ReaderPalettes[_theme];
        SetBackgroundColor(palette.Canvas);

        _top.Background = PaperTheme.BarBackground(Context!, palette.BarBackground, palette.BarBorder, bottomEdge: true);
        _bottom.Background = PaperTheme.BarBackground(Context!, palette.BarBackground, palette.BarBorder, bottomEdge: false);
        _optionsDivider.SetBackgroundColor(palette.BarBorder);

        _heading.SetTextColor(palette.Primary);
        foreach (var button in new[] { _backBtn, _directoryBtn, _settings, _mode, _direction, _cover, _fit })
        {
            if (button == null) continue;
            button.SetTextColor(palette.Primary);
            button.Background = PaperTheme.GhostRipple(Context!, 8f, palette.Ripple);
        }

        _counter.SetTextColor(palette.Primary);
        _counter.Background = PaperTheme.RippleSurface(Context!, palette.PillBackground, 7f, palette.PillBorder, palette.Ripple);

        PaperTheme.StyleSeekBar(Context!, _seek, palette.TrackBackground, palette.Accent, palette.ThumbFill, palette.Accent);

        _status.SetTextColor(palette.ToastForeground);
        _status.Background = PaperTheme.Shape(Context!, palette.ToastBackground, 18f, palette.BarBorder);
    }

    private void UpdateOptions()
    {
        _mode.Text = _layout switch { 1 => "单页", 2 => "双页", _ => "自动" };
        _direction.Text = _rtl ? "右至左" : "左至右";
        _surface.RightToLeft = _rtl;
        _cover.Text = _singleCover ? "独立封面" : "合并封面";
        _fit.Text = _fitWidth ? "适宽" : "整页";
        _cover.Enabled = Mode == ReaderMode.DoublePage;
        _cover.Alpha = _cover.Enabled ? 1f : 0.38f;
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
