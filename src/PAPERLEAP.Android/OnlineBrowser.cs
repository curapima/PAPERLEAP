using Android.App;
using Android.Content;
using Android.Content.Res;
using Android.Graphics;
using Android.Graphics.Drawables;
using Android.Text;
using Android.Views;
using Android.Views.InputMethods;
using Android.Widget;
using PAPERLEAP.Online;
using Orientation = Android.Widget.Orientation;

namespace Paperleap.Mobile;

internal sealed partial class OnlineBrowser : LinearLayout
{
    private const int Fill = ViewGroup.LayoutParams.MatchParent;
    private const int Wrap = ViewGroup.LayoutParams.WrapContent;
    private static readonly Color Ink = PaperTheme.PrimaryText;
    private static readonly Color Muted = PaperTheme.SecondaryText;
    private static readonly ChapterResumeCache ResumeCache = new(TimeProvider.System);
    private readonly Activity _activity;
    private readonly Action<BookEntry, IBook, ReadingOrder?> _read;
    private readonly Action<BookEntry> _favorite;
    private readonly Func<string, BookEntry?> _lookup;
    private readonly LinearLayout _catalog;
    private readonly EditText _query;
    private readonly TextView _sourcePicker;
    private readonly TextView _count;
    private readonly TextView _more;
    private readonly TextView _message;
    private readonly GridView _grid;
    private readonly CoverAdapter _covers;
    private readonly List<BookEntry> _books = [];
    private readonly HashSet<string> _seen = [];
    private IComicSource _source;
    private CancellationTokenSource _request = new();
    private CancellationTokenSource _coverRequest = new();
    private CancellationTokenSource? _resumeSpeculation;
    private ChapterPrefetch? _adjacent, _entrance;
    private LinearLayout? _detail;
    private BookEntry? _detailBook;
    private Action? _refreshProgress;
    private string _keyword = "";
    private int _offset;
    private bool _hasMore;
    private bool _searched;
    private bool _closed;
    private TextView? _compactAccount;
    public bool HasDetail => _detail != null;

    public void AdjustForHeight(bool compact)
    {
        if (_compactAccount != null)
            _compactAccount.Visibility = compact ? ViewStates.Visible : ViewStates.Gone;
    }

    public OnlineBrowser(Activity activity, Action<BookEntry, IBook, ReadingOrder?> read,
        Action<BookEntry> favorite, Func<string, BookEntry?> lookup) : base(activity)
    {
        _activity = activity;
        _read = read;
        _favorite = favorite;
        _lookup = lookup;
        Orientation = Orientation.Vertical;
        var width = activity.Resources!.Configuration!.ScreenWidthDp;
        var edge = Dp(Math.Max(16, (width - 840) / 2));
        SetPadding(edge, Dp(12), edge, 0);
        var saved = activity.GetPreferences(FileCreationMode.Private)?.GetString("source", null);
        _source = OnlineBook.Sources.FirstOrDefault(s => s.Id == saved) ?? OnlineBook.Sources[0];

        _catalog = new LinearLayout(activity) { Orientation = Orientation.Vertical };
        AddView(_catalog, Fill, Fill);

        // Desktop OnlineLibraryView search bar: crisp white outlined input + solid ink CTA.
        var search = Row();
        _query = PaperTheme.SearchInput(activity, "输入漫画名称搜索…");
        _query.ImeOptions = ImeAction.Search;
        _query.InputType = InputTypes.ClassText;
        _query.EditorAction += (_, args) =>
        {
            if (args.ActionId != ImeAction.Search) return;
            args.Handled = true;
            Search();
        };
        search.AddView(_query, Flexible(42));
        var searchBtn = Primary("搜索", Search);
        search.AddView(searchBtn, Dp(72), Dp(42));
        _catalog.AddView(search, Fill, Wrap);

        var tools = Row();
        tools.SetPadding(0, Dp(10), 0, Dp(10));
        _sourcePicker = Outlined(_source.Name + " ▾", PickSource);
        _sourcePicker.SetMaxWidth(Dp(170));
        tools.AddView(_sourcePicker, Wrap, Dp(36));
        var countHost = new FrameLayout(activity);
        _count = PaperTheme.CountBadge(activity, "");
        _count.Visibility = ViewStates.Invisible;
        countHost.AddView(_count, new FrameLayout.LayoutParams(Wrap, Wrap, GravityFlags.Center));
        tools.AddView(countHost, Flexible(36, 0));
        _more = Outlined("加载更多", () => _ = SearchAsync(true));
        _more.Visibility = ViewStates.Gone;
        tools.AddView(_more, Wrap, Dp(36));
        _catalog.AddView(tools, Fill, Wrap);
        _catalog.AddView(PaperTheme.Hairline(activity, PaperTheme.HairlineOverlay),
            new LayoutParams(Fill, Math.Max(1, Dp(1))) { BottomMargin = Dp(10) });

        _message = Notice(_catalog);
        _grid = Grid(100, 16);
        _covers = new CoverAdapter(this);
        _grid.Adapter = _covers;
        _grid.ItemClick += (_, args) =>
        {
            var entry = _books[args.Position];
            Open(_lookup(entry.Id) ?? entry, false);
        };
        _catalog.AddView(_grid, Fill, Fill);
    }

    protected override void OnAttachedToWindow()
    {
        base.OnAttachedToWindow();
        if (!_closed && !_searched && _detail is null) Search();
    }

    public override void OnVisibilityAggregated(bool isVisible)
    {
        base.OnVisibilityAggregated(isVisible);
        if (isVisible) _refreshProgress?.Invoke();
    }

    public static Task<Bitmap?> CoverAsync(BookEntry entry, CancellationToken token) =>
        OnlineBook.CoverAsync(entry, token);

    public bool Back()
    {
        if (_closed || _detail is null) return false;
        CancelResumeSpeculation();
        NextRequest();
        RemoveView(_detail);
        _detail = null;
        _compactAccount = null;
        ((MainActivity)_activity).AdjustNavigation();
        _detailBook = null;
        _refreshProgress = null;
        _catalog.Visibility = ViewStates.Visible;
        if (!_searched) Search();
        else
        {
            ResetCoverRequest();
            _covers.NotifyDataSetChanged();
            _more.Visibility = _hasMore ? ViewStates.Visible : ViewStates.Gone;
            ShowCount();
        }
        return true;
    }

    public void Close()
    {
        if (_closed) return;
        _closed = true;
        _accountDialog?.Dismiss();
        _refreshProgress = null;
        CancelResumeSpeculation();
        CancelChapterPrefetch();
        _request.Cancel();
        _request.Dispose();
        _coverRequest.Cancel();
        _coverRequest.Dispose();
        _grid.Adapter = null;
    }

    public void CancelChapterPrefetch()
    {
        _entrance?.Cancel();
        _adjacent?.Cancel();
        _entrance = _adjacent = null;
    }

    private void CancelResumeSpeculation()
    {
        var current = _resumeSpeculation;
        _resumeSpeculation = null;
        if (current == null) return;
        current.Cancel();
        current.Dispose();
    }

    private CancellationToken NextRequest(ChapterPrefetch? entering = null)
    {
        if (entering != null) _adjacent = null;
        CancelChapterPrefetch();
        _entrance = entering;
        _request.Cancel();
        _request.Dispose();
        _request = new CancellationTokenSource();
        return _request.Token;
    }

    private void PickSource()
    {
        var sources = OnlineBook.Sources;
        new AlertDialog.Builder(_activity)
            .SetTitle("选择漫画源")!
            .SetItems(sources.Select(s => s.Name).ToArray(), (_, args) =>
            {
                if (_closed) return;
                SelectSource(sources[args.Which]);
            })!
            .SetPositiveButton("＋ 自定义图源", (_, _) => AddRemote())!
            .Show();
    }

    private void Search()
    {
        if (_closed) return;
        _query.ClearFocus();
        if (_activity.GetSystemService(Context.InputMethodService) is InputMethodManager input)
            input.HideSoftInputFromWindow(_query.WindowToken, 0);
        _keyword = _query.Text?.Trim() ?? "";
        _ = SearchAsync(false);
    }

    private void ResetCoverRequest()
    {
        _coverRequest.Cancel();
        _coverRequest.Dispose();
        _coverRequest = new CancellationTokenSource();
    }

    private async Task SearchAsync(bool append)
    {
        if (_closed) return;
        var token = NextRequest();
        var source = _source;
        var query = _keyword;
        if (!append)
        {
            ResetCoverRequest();
            _books.Clear();
            _seen.Clear();
            _offset = 0;
            _searched = _hasMore = false;
            _covers.NotifyDataSetChanged();
        }
        var offset = _offset;
        _count.Text = "加载中…";
        _count.Visibility = ViewStates.Visible;
        _more.Visibility = ViewStates.Gone;
        _message.Visibility = ViewStates.Gone;
        try
        {
            await SourceProfiles.Ready;
            token.ThrowIfCancellationRequested();
            var result = await Task.Run(() => source.SearchAsync(query, offset, 24, token), token);
            token.ThrowIfCancellationRequested();
            _offset += result.Comics.Count;
            var before = _books.Count;
            foreach (var comic in result.Comics)
            {
                if (!_seen.Add(comic.Id)) continue;
                _books.Add(new BookEntry($"online:{source.Id}:{comic.Id}", comic.Title,
                    source.Id, comic.Id, CoverUrl: comic.CoverUrl));
            }
            _searched = true;
            _hasMore = result.HasMore && _books.Count > before;
            _covers.NotifyDataSetChanged();
            if (!append) _grid.SetSelection(0);
            ShowCount();
            _more.Text = "加载更多";
            _more.Visibility = _hasMore ? ViewStates.Visible : ViewStates.Gone;
            if (_books.Count == 0) ShowNotice(_message, "没找到这部漫画，试试其他书名或切换漫画源。");
        }
        catch (Exception error) when (!token.IsCancellationRequested)
        {
            _count.Text = "加载失败";
            _more.Text = "重试";
            _more.Visibility = ViewStates.Visible;
            ShowNotice(_message, ErrorText(error));
        }
        catch (Exception) when (token.IsCancellationRequested) { }
    }

    private void ShowCount()
    {
        _count.Text = (_keyword.Length == 0 ? "热门" : "找到") + $" {_books.Count} 本";
        _count.Visibility = ViewStates.Visible;
    }

    public void Open(BookEntry entry, bool resume)
    {
        if (_closed) return;
        _detailBook = entry;
        _refreshProgress = null;
        if (_detail is not null) RemoveView(_detail);
        _catalog.Visibility = ViewStates.Gone;
        // Hidden search results share the reader's background download slots.
        _coverRequest.Cancel();
        if (OnlineBook.TryGetCachedCover(entry) is { } cachedCover)
            ((MainActivity)_activity).ShowBackdrop(entry.Id, cachedCover);

        var detail = _detail = new LinearLayout(_activity) { Orientation = Orientation.Vertical };
        AddView(detail, Fill, Fill);

        var header = Row();
        var backBtn = new ImageButton(_activity)
        {
            ContentDescription = "返回",
            Background = PaperTheme.RippleSurface(_activity, PaperTheme.AppBackground, 8f, PaperTheme.StrongBorder)
        };
        backBtn.SetImageResource(Resource.Drawable.arrow_left);
        backBtn.ImageTintList = ColorStateList.ValueOf(PaperTheme.PrimaryText);
        backBtn.SetScaleType(ImageView.ScaleType.CenterInside);
        backBtn.SetPadding(Dp(9), Dp(9), Dp(9), Dp(9));
        backBtn.Click += (_, _) => Back();
        header.AddView(backBtn, new LayoutParams(Dp(38), Dp(36)) { RightMargin = Dp(10) });

        var title = Label(entry.Title, 16, PaperTheme.PrimaryText, true);
        title.SetMaxLines(2);
        title.Gravity = GravityFlags.CenterVertical;
        header.AddView(title, Flexible(44));

        _compactAccount = Outlined("账号与图源", ShowAccount);
        header.AddView(_compactAccount, new LayoutParams(Wrap, Dp(36)) { RightMargin = Dp(6) });
        ((MainActivity)_activity).AdjustNavigation();

        var saved = _lookup(entry.Id) is not null;
        var save = Outlined(saved ? "已收藏" : "收藏");
        StyleFavoriteButton(save, saved);
        save.Click += (_, _) =>
        {
            _favorite(_lookup(entry.Id) ?? entry);
            StyleFavoriteButton(save, true);
        };
        header.AddView(save, Wrap, Dp(36));
        detail.AddView(header, Fill, Wrap);

        var status = Notice(detail);
        var source = OnlineBook.Sources.FirstOrDefault(s => s.Id == entry.Source);
        if (source is null || string.IsNullOrEmpty(entry.ComicId))
        {
            NextRequest();
            ShowNotice(status, "没有找到这本书对应的漫画源。");
            return;
        }
        _ = LoadChaptersAsync(detail, source, entry, status, save, resume);
    }

    private void StyleFavoriteButton(TextView button, bool saved)
    {
        button.Text = saved ? "已收藏" : "收藏";
        button.Enabled = !saved;
        button.Alpha = saved ? 0.52f : 1f;
    }

    private async Task LoadChaptersAsync(LinearLayout detail, IComicSource source, BookEntry entry,
        TextView status, TextView save, bool resume)
    {
        CancelResumeSpeculation();
        var token = NextRequest();
        ShowNotice(status, $"正在读取 {source.Name} 的目录…");
        CancellationTokenSource? speculativeCts = null;
        try
        {
            await Downloads.Ready;
            token.ThrowIfCancellationRequested();
            var scope = AccountSettings.CacheScope(source);
            var metered = source is IAccountComicSource;
            Task<IReadOnlyList<OnlinePage>>? speculativePages = null;
            if (resume && !string.IsNullOrEmpty(entry.ChapterId) &&
                Downloads.Find(source, entry.ComicId!, entry.ChapterId) is not { Complete: true } &&
                !ResumeCache.HasFreshPages(scope, entry.ComicId!, entry.ChapterId))
            {
                speculativeCts = _resumeSpeculation = new CancellationTokenSource();
                var warmToken = speculativeCts.Token;
                var resumeChapterId = entry.ChapterId;
                speculativePages = Task.Run(async () =>
                {
                    var list = await source.GetPagesAsync(entry.ComicId!, resumeChapterId, warmToken)
                        .ConfigureAwait(false);
                    if (!metered && list.Count > 0 && !warmToken.IsCancellationRequested)
                    {
                        var index = entry.ResumeIndex(list.Count);
                        _ = OnlineBook.WarmPageAsync(scope, list[index], warmToken);
                        if (index + 1 < list.Count)
                            _ = OnlineBook.PrefetchAsync(scope, list[index + 1], warmToken);
                    }
                    return list;
                }, warmToken);
            }

            var directory = await ResumeCache.ChaptersAsync(source, entry.ComicId!,
                resume ? entry.ChapterId : null, token);
            var chapters = await Task.Run(() => new OnlineChapters(directory, entry.ChapterId), token);
            token.ThrowIfCancellationRequested();
            var prefs = _activity.GetPreferences(FileCreationMode.Private)!;
            chapters.Descending = prefs.GetBoolean("descending", false);
            status.Visibility = ViewStates.Gone;

            var tools = Row();
            tools.SetPadding(0, Dp(10), 0, Dp(10));
            var grid = Grid(100, 8);
            var adapter = new ChapterAdapter(this, chapters, source, entry.ComicId!);
            grid.Adapter = adapter;
            var groupPicker = Outlined("");
            var order = Outlined("正序");
            var start = Primary("");
            groupPicker.Click += (_, _) => PickGroup();
            order.Click += (_, _) =>
            {
                chapters.Descending = !chapters.Descending;
                prefs.Edit()!.PutBoolean("descending", chapters.Descending)!.Apply();
                DisplayGroup();
            };
            start.Click += (_, _) => Read(chapters.Start);
            tools.AddView(groupPicker, Flexible(38));
            tools.AddView(order, new LayoutParams(Wrap, Dp(38)) { RightMargin = Dp(8) });
            tools.AddView(start, Flexible(38, 0));
            detail.AddView(tools, Fill, Wrap);

            var actions = Row();
            var filter = PaperTheme.SearchInput(_activity, "筛选章节…");
            filter.TextChanged += (_, _) =>
            {
                adapter.Filter = filter.Text?.Trim() ?? "";
                DisplayGroup();
            };
            var main = (MainActivity)_activity;
            actions.AddView(filter, Flexible(40));
            actions.AddView(Outlined("下载与管理", () =>
            {
                var group = chapters.Group;
                new AlertDialog.Builder(_activity).SetTitle("长按章节可单独下载")!
                    .SetItems(["下载 " + chapters.Start.Title, $"下载本组全部 {group.Length} 章", "本书下载", "所有下载"], (_, e) =>
                    {
                        if (_closed || _detail != detail) return;
                        switch (e.Which)
                        {
                            case 0: main.QueueChapters(entry, source, group, chapters.Start); break;
                            case 1:
                                new AlertDialog.Builder(_activity).SetTitle("下载整组？")!
                                    .SetMessage($"将下载 {group.Length} 章，可能消耗较多流量、空间或账号额度。")!
                                    .SetNegativeButton("取消", (_, _) => { })!
                                    .SetPositiveButton("下载", (_, _) => main.QueueChapters(entry, source, group, null))!.Show();
                                break;
                            case 2: main.DownloadCenter(entry.Id); break;
                            case 3: main.DownloadCenter(); break;
                        }
                    })!.Show();
            }), Wrap, Dp(40));
            actions.SetPadding(0, 0, 0, Dp(10));
            detail.AddView(actions, Fill, Wrap);
            detail.AddView(PaperTheme.Hairline(_activity, PaperTheme.HairlineOverlay),
                new LayoutParams(Fill, Math.Max(1, Dp(1))) { BottomMargin = Dp(10) });
            detail.AddView(grid, Fill, Fill);
            grid.ItemClick += (_, args) => Read(adapter[args.Position]);
            grid.ItemLongClick += (_, args) =>
            {
                args.Handled = true;
                main.QueueChapters(entry, source, chapters.Group, adapter[args.Position]);
            };
            void RefreshDownloads()
            {
                adapter.RefreshDownloads();
                adapter.NotifyDataSetChanged();
            }
            Downloads.Changed += RefreshDownloads;
            detail.ViewDetachedFromWindow += (_, _) => Downloads.Changed -= RefreshDownloads;
            _refreshProgress = () =>
            {
                // Only a successfully rendered page updates the shelf.
                var saved = _lookup(entry.Id);
                StyleFavoriteButton(save, saved is not null);
                chapters.Last = saved?.ChapterId is { } id
                    ? chapters.Groups.SelectMany(g => g).FirstOrDefault(ch => ch.Id == id) : null;
                start.Text = chapters.Start == chapters.Last ? "继续阅读" : "开始阅读";
                adapter.NotifyDataSetChanged();
            };
            DisplayGroup();
            if (resume && chapters.Last is not null)
            {
                var preloaded = chapters.Last.Id == entry.ChapterId &&
                    speculativePages is { IsFaulted: false, IsCanceled: false } ? speculativePages : null;
                if (preloaded == null) CancelResumeSpeculation();
                Read(chapters.Last, continuing: true, preloaded: preloaded);
            }
            else
            {
                CancelResumeSpeculation();
                if (resume && entry.ChapterId is not null)
                    ShowNotice(status, "上次阅读的章节已不在目录中，请重新选择。");
            }

            void PickGroup()
            {
                new AlertDialog.Builder(_activity)
                    .SetTitle(source.Name + " · 章节分组")!
                    .SetItems(chapters.Groups.Select(g => $"{GroupName(g[0].Group)}  ·  {g.Length} 章").ToArray(),
                        (_, args) =>
                        {
                            if (_closed || _detail != detail) return;
                            CancelResumeSpeculation();
                            NextRequest();
                            status.Visibility = ViewStates.Gone;
                            chapters.GroupIndex = args.Which;
                            DisplayGroup();
                        })!
                    .Show();
            }

            void DisplayGroup()
            {
                adapter.Rebuild();
                adapter.NotifyDataSetChanged();
                grid.SetSelection(0);
                var group = chapters.Group;
                groupPicker.Text = $"{GroupName(group[0].Group)} {adapter.Count} ▾";
                order.Text = chapters.Descending ? "倒序" : "正序";
                start.Text = chapters.Start == chapters.Last ? "继续阅读" : "开始阅读";
            }

            void Read(OnlineChapter chapter, bool fromEnd = false, bool continuing = false,
                Task<IReadOnlyList<OnlinePage>>? preloaded = null)
            {
                if (_closed || _detail != detail)
                {
                    ((MainActivity)_activity).EndChapterSwitch();
                    return;
                }
                var group = chapters.Group;
                var position = Array.IndexOf(group, chapter);
                if (position < 0)
                {
                    ((MainActivity)_activity).EndChapterSwitch();
                    return;
                }
                if (preloaded == null) CancelResumeSpeculation();
                _ = ReadAsync(source, entry, group, status, new ReadingOrder("章",
                    group.Select(c => c.Title).ToArray(), position, i => Read(group[i]))
                {
                    OpenPrevious = position > 0 ? () => Read(group[position - 1], true) : null,
                    StartBackward = fromEnd
                }, continuing, preloaded);
            }
        }
        catch (Exception error) when (!token.IsCancellationRequested)
        {
            if (_resumeSpeculation == speculativeCts) CancelResumeSpeculation();
            ShowNotice(status, ErrorText(error));
            detail.AddView(Primary("重新获取目录", () => Open(entry, resume)),
                new LayoutParams(Fill, Dp(42)) { BottomMargin = Dp(8) });
            detail.AddView(Outlined("查看离线下载", () => ((MainActivity)_activity).DownloadCenter(entry.Id)),
                new LayoutParams(Fill, Dp(42)));
        }
        catch (Exception) when (token.IsCancellationRequested)
        {
            if (_resumeSpeculation == speculativeCts) CancelResumeSpeculation();
        }
    }

    private async Task ReadAsync(IComicSource source, BookEntry entry, OnlineChapter[] group,
        TextView status, ReadingOrder order, bool resume, Task<IReadOnlyList<OnlinePage>>? preloaded = null)
    {
        var chapter = group[order.Position];
        var comic = entry.ComicId!;
        var token = CancellationToken.None;
        try
        {
            var scope = AccountSettings.CacheScope(source);
            var cached = Downloads.Find(source, comic, chapter.Id);
            var entering = cached is not { Complete: true } &&
                _adjacent is { Pages.IsCanceled: false, Pages.IsFaulted: false } pending &&
                pending.Matches(scope, comic, chapter) ? pending : null;
            token = NextRequest(entering);
            ShowNotice(status, $"正在载入 {chapter.Title}…");
            IBook book;
            if (cached is { Complete: true }) book = new OfflineBook(cached.Info);
            else
            {
                var metered = source is IAccountComicSource;
                var pages = await ResumeCache.PagesAsync(source, scope, comic, chapter.Id, resume, entering, token, preloaded);
                token.ThrowIfCancellationRequested();
                book = new OnlineBook(scope, pages, metered);
                var position = order.Position;
                order = order with
                {
                    Prefetch = (page, backward) =>
                    {
                        if (_closed || token.IsCancellationRequested) return;
                        var target = ChapterPrefetch.Target(group, position, page, pages.Count, backward, metered);
                        if (target != null && _adjacent?.Matches(scope, comic, target) == true) return;
                        _adjacent?.Cancel();
                        _adjacent = null;
                        if (target == null || AccountSettings.CacheScope(source) != scope ||
                            Downloads.Find(source, comic, target.Id) is { Complete: true }) return;
                        _adjacent = new ChapterPrefetch(scope, comic, target, backward, metered,
                            source.GetPagesAsync, OnlineBook.PrefetchAsync);
                    }
                };
            }
            token.ThrowIfCancellationRequested();
            if (book.Count == 0) throw new InvalidDataException("这章暂时没有可读的页面。");
            var saved = _lookup(entry.Id) ?? entry;
            var current = entry with
            {
                ChapterId = chapter.Id, ChapterTitle = chapter.Title, Count = book.Count,
                Page = order.StartBackward ? book.Count - 1 :
                    saved.ChapterId == chapter.Id ? saved.ResumeIndex(book.Count) : 0
            };
            status.Visibility = ViewStates.Gone;
            _read(current, book, order);
        }
        catch (Exception error) when (!token.IsCancellationRequested)
        {
            CancelResumeSpeculation();
            CancelChapterPrefetch();
            ((MainActivity)_activity).EndChapterSwitch();
            ShowNotice(status, ErrorText(error));
        }
        catch (Exception) when (token.IsCancellationRequested)
        {
            CancelResumeSpeculation();
            ((MainActivity)_activity).EndChapterSwitch();
        }
    }

    public void CancelPendingRequest()
    {
        CancelResumeSpeculation();
        NextRequest();
    }

    private static string GroupName(string name) => name switch
    {
        "chapter" or "default" or "" => "连载",
        "book" => "单行本",
        _ => name
    };

    private static string ErrorText(Exception error)
    {
        var message = OnlineImageCache.DescribeError(error);
        if (message.Contains("源设置", StringComparison.Ordinal))
            return "漫画源未开放访问或当前线路不可用，请切换漫画源。";
        return error is OperationCanceledException ? "连接超时，请重试或切换漫画源。" : message;
    }

    private int Dp(int value) => PaperTheme.Dp(_activity, value);

    private TextView Label(string text, float size, Color color, bool bold = false)
    {
        var label = PaperTheme.Label(_activity, text, size, color, bold);
        label.Ellipsize = TextUtils.TruncateAt.End;
        return label;
    }

    private TextView Primary(string text, Action? click = null)
    {
        var btn = PaperTheme.PrimaryButton(_activity, text, click, sizeSp: 13f);
        btn.SetPadding(Dp(12), 0, Dp(12), 0);
        return btn;
    }

    private TextView Outlined(string text, Action? click = null, Color? textColor = null)
    {
        var btn = PaperTheme.OutlinedButton(_activity, text, click, sizeSp: 13f, textColor: textColor);
        btn.SetPadding(Dp(12), 0, Dp(12), 0);
        return btn;
    }

    private TextView Notice(LinearLayout container)
    {
        var notice = Label("", 13, PaperTheme.SecondaryText);
        notice.SetPadding(Dp(8), Dp(12), Dp(8), Dp(12));
        notice.Gravity = GravityFlags.Center;
        notice.SetMaxLines(3);
        notice.Visibility = ViewStates.Gone;
        container.AddView(notice, Fill, Wrap);
        return notice;
    }

    private static void ShowNotice(TextView notice, string message)
    {
        notice.Text = message;
        notice.Visibility = ViewStates.Visible;
    }

    private LinearLayout Row()
    {
        var row = new LinearLayout(_activity) { Orientation = Orientation.Horizontal };
        row.SetGravity(GravityFlags.CenterVertical);
        return row;
    }

    private LayoutParams Flexible(int height = 42, int end = 8) =>
        new(0, Dp(height), 1) { RightMargin = Dp(end) };

    private GridView Grid(int width, int gap)
    {
        var grid = new GridView(_activity) { StretchMode = StretchMode.StretchColumnWidth };
        grid.SetNumColumns((int)StretchMode.AutoFit);
        grid.SetColumnWidth(Dp(width));
        grid.SetHorizontalSpacing(Dp(12));
        grid.SetVerticalSpacing(Dp(gap));
        grid.VerticalScrollBarEnabled = false;
        grid.SetClipToPadding(false);
        grid.SetPadding(0, 0, 0, Dp(18));
        grid.Selector = new ColorDrawable(Color.Transparent);
        return grid;
    }

    private sealed class ChapterAdapter(OnlineBrowser owner, OnlineChapters chapters, IComicSource source, string comic)
        : BaseAdapter<OnlineChapter>
    {
        private OnlineChapter[] _visible = [];
        private Dictionary<string, bool> _downloadComplete = new(StringComparer.Ordinal);
        public string Filter { get; set; } = "";

        public void RefreshDownloads()
        {
            var scope = AccountSettings.CacheScope(source);
            var map = new Dictionary<string, bool>(StringComparer.Ordinal);
            foreach (var state in Downloads.Store.Snapshot())
            {
                if (state.Info.Scope == scope && state.Info.Comic == comic)
                    map[state.Info.Chapter.Id] = state.Complete;
            }
            _downloadComplete = map;
        }

        public void Rebuild()
        {
            RefreshDownloads();
            _visible = Enumerable.Range(0, chapters.Group.Length).Select(i => chapters[i])
                .Where(c => c.Title.Contains(Filter, StringComparison.OrdinalIgnoreCase)).ToArray();
        }

        public override OnlineChapter this[int position] => _visible[position];
        public override int Count => _visible.Length;
        public override long GetItemId(int position) => position;

        public override View GetView(int position, View? convertView, ViewGroup? parent)
        {
            var label = convertView as TextView;
            if (label is null)
            {
                label = owner.Label("", 12.5f, PaperTheme.PrimaryText);
                label.SetHeight(owner.Dp(48));
                label.SetPadding(owner.Dp(8), 0, owner.Dp(8), 0);
                label.Gravity = GravityFlags.Center;
                label.SetMaxLines(2);
            }
            var chapter = this[position];
            var isLast = chapters.Last == chapter;
            label.Text = _downloadComplete.TryGetValue(chapter.Id, out var complete)
                ? (complete ? "✓ " : "↓ ") + chapter.Title
                : chapter.Title;
            label.SetTextColor(isLast ? Color.White : PaperTheme.PrimaryText);
            label.SetTypeface(Typeface.Default, isLast ? TypefaceStyle.Bold : TypefaceStyle.Normal);
            label.Background = isLast
                ? PaperTheme.Shape(owner._activity, PaperTheme.Ink, 8f)
                : PaperTheme.Shape(owner._activity, PaperTheme.CardFrosted, 8f, PaperTheme.StrongBorder);
            return label;
        }
    }

    private sealed class CoverAdapter(OnlineBrowser owner) : BaseAdapter<BookEntry>
    {
        public override BookEntry this[int position] => owner._books[position];
        public override int Count => owner._books.Count;
        public override long GetItemId(int position) => position;

        public override View GetView(int position, View? convertView, ViewGroup? parent)
        {
            var card = convertView as LinearLayout;
            if (card is null)
            {
                card = new LinearLayout(owner._activity) { Orientation = Orientation.Vertical };
                var image = new CoverImage(owner._activity)
                {
                    Background = PaperTheme.Shape(owner._activity, PaperTheme.ControlHover, 6f),
                    ClipToOutline = true
                };
                image.SetScaleType(ImageView.ScaleType.CenterCrop);
                card.AddView(image, Fill, Wrap);
                var title = owner.Label("", 13, PaperTheme.Ink, true);
                title.SetLines(2);
                title.SetPadding(owner.Dp(1), owner.Dp(8), owner.Dp(1), 0);
                card.AddView(title, Fill, Wrap);
            }
            var entry = this[position];
            ((TextView)card.GetChildAt(1)!).Text = entry.Title;
            _ = ((CoverImage)card.GetChildAt(0)!).BindAsync(entry, owner._coverRequest.Token,
                position == 0 ? bitmap => ((MainActivity)owner._activity).ShowBackdrop(entry.Id, bitmap) : null);
            return card;
        }
    }

    private sealed class CoverImage(Context context) : PosterView(context)
    {
        private string? _id;
        private CancellationTokenSource? _pending;

        public async Task BindAsync(BookEntry entry, CancellationToken token, Action<Bitmap>? onLoaded = null)
        {
            if (_id == entry.Id && (Drawable is not null || _pending is { IsCancellationRequested: false })) return;
            _pending?.Cancel();
            _pending = null;
            _id = entry.Id;
            if (OnlineBook.TryGetCachedCover(entry) is { } cached)
            {
                SetImageBitmap(cached);
                onLoaded?.Invoke(cached);
                return;
            }
            using var request = _pending = CancellationTokenSource.CreateLinkedTokenSource(token);
            BindTitle(entry.Title);
            var bitmap = await CoverAsync(entry, request.Token);
            if (_pending != request) return;
            _pending = null;
            if (!request.IsCancellationRequested && bitmap is not null)
            {
                SetImageBitmap(bitmap);
                onLoaded?.Invoke(bitmap);
            }
        }
    }
}
