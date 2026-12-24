using Android.Content;
using Android.Content.Res;
using Android.Graphics;
using Android.Graphics.Drawables;
using Android.Text;
using Android.Views;
using Orientation = Android.Widget.Orientation;
using Uri = Android.Net.Uri;
using RowParams = Android.Widget.LinearLayout.LayoutParams;

namespace Paperleap.Mobile;

public sealed partial class MainActivity
{
    private const int Fill = ViewGroup.LayoutParams.MatchParent;
    private const int Wrap = ViewGroup.LayoutParams.WrapContent;
    private static readonly Color Paper = PaperTheme.BackdropPaper;
    private static readonly Color Ink = PaperTheme.PrimaryText;
    private static readonly Color Muted = PaperTheme.SecondaryText;
    private TextView _shelfTab = null!, _webTab = null!, _libraryTab = null!, _accounts = null!;
    private LinearLayout _header = null!, _tabs = null!;
    private View _logo = null!;
    private string _shelfQuery = "";
    private int _shelfScope;
    private LibrarySort _shelfSort = LibrarySort.Recent;

    private int Dp(int size) => PaperTheme.Dp(this, size);
    private GradientDrawable Rounded(Color color, int radius, Color? stroke = null) =>
        PaperTheme.Shape(this, color, radius, stroke);

    private TextView Label(string text, float size, Color color, bool bold = false) =>
        PaperTheme.Label(this, text, size, color, bold);

    private TextView PrimaryButton(string text, Action click, int icon = 0, float size = 13.5f) =>
        PaperTheme.PrimaryButton(this, text, click, icon, size);

    private TextView OutlinedButton(string text, Action click, int icon = 0, float size = 13.5f, Color? color = null) =>
        PaperTheme.OutlinedButton(this, text, click, icon, size, color);

    private TextView GhostButton(string text, Action click, int icon = 0, float size = 13.5f, Color? color = null, bool bold = false) =>
        PaperTheme.GhostButton(this, text, click, icon, size, color, bold);

    private LinearLayout Row()
    {
        var row = new LinearLayout(this);
        row.SetGravity(GravityFlags.CenterVertical);
        return row;
    }

    private LinearLayout Column() => new(this) { Orientation = Orientation.Vertical };
    private RowParams Weighted(int height) => new(0, height, 1);

    private void BuildHome()
    {
        _root.SetBackgroundColor(PaperTheme.BackdropPaper);
        _homeStage = new FrameLayout(this);
        _backdrop = new VinylBackdropView(this);
        _homeStage.AddView(_backdrop, Fill, Fill);
        _home = Column();
        _homeStage.AddView(_home, Fill, Fill);
        _root.AddView(_homeStage, Fill, Fill);

        // Desktop-style translucent top bar with PL brand mark + 1dp bottom hairline.
        var header = _header = Row();
        header.Background = PaperTheme.BarBackground(this, PaperTheme.HeaderFrosted, PaperTheme.SubtleBorder, bottomEdge: true);
        header.SetPadding(Dp(16), 0, Dp(8), 0);
        var logo = _logo = PaperTheme.BrandMark(this);
        header.AddView(logo, Dp(26), Dp(26));
        var name = Label("PAPERLEAP", 15, PaperTheme.PrimaryText, true);
        name.SetMaxLines(1);
        name.SetHorizontallyScrolling(false);
        name.SetAutoSizeTextTypeUniformWithConfiguration(11, 15, 1, (int)Android.Util.ComplexUnitType.Sp);
        name.LetterSpacing = 0.06f;
        name.SetPadding(Dp(9), 0, 0, 0);
        header.AddView(name, Weighted(Fill));

        _updateButton = PrimaryButton("新版", ShowUpdates, size: 12f);
        _updateButton.SetPadding(Dp(10), 0, Dp(10), 0);
        _updateButton.Visibility = ViewStates.Gone;
        header.AddView(_updateButton, new RowParams(Wrap, Dp(34)) { RightMargin = Dp(6) });

        _accounts = OutlinedButton("账号与图源", () => _online?.ShowAccount(), size: 12.5f);
        _accounts.SetPadding(Dp(11), 0, Dp(11), 0);
        header.AddView(_accounts, new RowParams(Wrap, Dp(34)) { RightMargin = Dp(4) });

        var downloads = GhostButton("离线下载", () => DownloadCenter(), size: 13f, color: PaperTheme.LibrarySubtext);
        downloads.SetPadding(Dp(10), 0, Dp(10), 0);
        header.AddView(downloads, Wrap, Dp(38));
        _downloadButton = downloads;

        var menu = new ImageButton(this)
        {
            ContentDescription = "帮助与关于",
            Background = PaperTheme.GhostRipple(this, 8f)
        };
        menu.SetImageResource(Resource.Drawable.more);
        menu.ImageTintList = ColorStateList.ValueOf(PaperTheme.IconStroke);
        menu.SetScaleType(ImageView.ScaleType.CenterInside);
        menu.SetPadding(Dp(10), Dp(10), Dp(10), Dp(10));
        menu.Click += (_, _) => Help();
        header.AddView(menu, Dp(42), Dp(42));
        _home.AddView(header, Fill, Dp(56));

        _content = new FrameLayout(this);
        _home.AddView(_content, new RowParams(Fill, 0, 1));

        // Crisp white bottom navigation bar with 1dp top hairline and desktop NavTabActive styling.
        var tabs = _tabs = Row();
        tabs.Background = PaperTheme.BarBackground(this, PaperTheme.AppBackground, PaperTheme.SubtleBorder, bottomEdge: false);
        tabs.SetPadding(Dp(10), Dp(7), Dp(10), Dp(9));
        _shelfTab = CreateNavTab("我的书架", ShowShelf, Resource.Drawable.books);
        _libraryTab = CreateNavTab("本地书库", () => ShowLibraries(), Resource.Drawable.folder);
        _webTab = CreateNavTab("在线书库", () => ShowOnline(), Resource.Drawable.planet);
        tabs.AddView(_shelfTab, new RowParams(0, Dp(44), 1) { RightMargin = Dp(4) });
        tabs.AddView(_libraryTab, new RowParams(0, Dp(44), 1) { LeftMargin = Dp(2), RightMargin = Dp(2) });
        tabs.AddView(_webTab, new RowParams(0, Dp(44), 1) { LeftMargin = Dp(4) });
        _home.AddView(tabs, Fill, Wrap);
    }

    private TextView CreateNavTab(string text, Action click, int icon)
    {
        var tab = Label(text, 13f, PaperTheme.SecondaryText);
        tab.Gravity = GravityFlags.Center;
        tab.Focusable = true;
        tab.SetSingleLine();
        tab.SetAutoSizeTextTypeUniformWithConfiguration(10, 13, 1, (int)Android.Util.ComplexUnitType.Sp);
        PaperTheme.ApplyLeadingIcon(this, tab, icon, PaperTheme.SecondaryText, text, 17);
        tab.Click += (_, _) => click();
        return tab;
    }

    private TextView _downloadButton = null!;

    internal void AdjustNavigation()
    {
        var config = Resources!.Configuration!;
        bool compact = config.ScreenHeightDp < 430;
        bool chapter = compact && _online?.HasDetail == true;
        _header.Visibility = chapter ? ViewStates.Gone : ViewStates.Visible;
        _logo.Visibility = config.ScreenWidthDp < 352 && _online != null ? ViewStates.Gone : ViewStates.Visible;
        _header.LayoutParameters = new RowParams(Fill, Dp(compact ? 46 : 56));
        _tabs.Visibility = chapter ? ViewStates.Gone : ViewStates.Visible;
        _tabs.SetPadding(Dp(10), Dp(compact ? 2 : 7), Dp(10), Dp(compact ? 2 : 9));
        _online?.AdjustForHeight(compact);
    }

    private void SelectTab(bool web)
    {
        AdjustNavigation();
        _accounts.Visibility = web ? ViewStates.Visible : ViewStates.Gone;
        _downloadButton.Visibility = web ? ViewStates.Gone : ViewStates.Visible;
        foreach (var tab in new[] { _shelfTab, _libraryTab, _webTab })
        {
            var active = tab == (web ? _webTab : _localTab ? _libraryTab : _shelfTab);
            tab.Selected = active;
            tab.SetTextColor(active ? PaperTheme.PrimaryText : PaperTheme.SecondaryText);
            tab.SetTypeface(Typeface.Default, active ? TypefaceStyle.Bold : TypefaceStyle.Normal);
            var icon = tab.GetCompoundDrawables()[0];
            icon?.SetTint(active ? PaperTheme.Ink : PaperTheme.SecondaryText);
            tab.Background = active
                ? PaperTheme.RippleSurface(this, PaperTheme.ControlHover, 8f, PaperTheme.StrongBorder)
                : PaperTheme.GhostRipple(this, 8f);
        }
    }

    private void ShowShelf()
    {
        LeaveLibrary();
        _route = null;
        _directory = null;
        _online?.Close();
        _online = null;
        _covers?.Cancel();
        _covers?.Dispose();
        _covers = new CancellationTokenSource();
        SelectTab(false);
        _content.RemoveAllViews();

        var scroll = new ScrollView(this) { VerticalScrollBarEnabled = false };
        _content.AddView(scroll, Fill, Fill);
        var body = Column();
        var width = Resources!.Configuration!.ScreenWidthDp;
        var edge = Dp(Math.Max(16, (width - 840) / 2));
        body.SetPadding(edge, Dp(16), edge, Dp(28));
        scroll.AddView(body, Fill, Wrap);

        var latest = _shelf.Books.FirstOrDefault(b => b.Count > 0 && b.Id != BookEntry.GuideId);
        if (latest == null)
        {
            body.AddView(GuideCard(), Fill, Dp(184));
        }
        else
        {
            body.AddView(ResumeCard(latest), Fill, Dp(156));
        }

        // Primary & Outlined import action pair matching desktop titlebar CTA hierarchy.
        var imports = Row();
        imports.SetPadding(0, Dp(14), 0, Dp(6));
        imports.AddView(PrimaryButton("打开文件", () => Pick(PickFile), Resource.Drawable.file), Weighted(Dp(46)));
        imports.AddView(new Space(this), Dp(10), 1);
        imports.AddView(OutlinedButton("图片文件夹", () => Pick(PickFolder), Resource.Drawable.folder), Weighted(Dp(46)));
        body.AddView(imports, Fill, Wrap);

        var all = _shelf.Books.Where(b => b.Id != BookEntry.GuideId).ToArray();
        if (all.Length == 0)
        {
            var formats = Label("支持 PDF、CBZ、ZIP、7Z 和常用图片格式", 12, PaperTheme.SecondaryText);
            formats.Gravity = GravityFlags.Center;
            body.AddView(formats, Fill, Dp(28));

            var divider = PaperTheme.Hairline(this, PaperTheme.HairlineOverlay);
            body.AddView(divider, new RowParams(Fill, Math.Max(1, Dp(1))) { TopMargin = Dp(14), BottomMargin = Dp(18) });

            var sectionTitle = Label("在线书架", 18, PaperTheme.PrimaryText, true);
            body.AddView(sectionTitle, new RowParams(Fill, Wrap) { BottomMargin = Dp(12) });

            // Translucent gallery empty card matching desktop OnlineShelfEmpty.
            var explore = Row();
            explore.Background = PaperTheme.RippleSurface(this, PaperTheme.CardFrosted, 10f, PaperTheme.HairlineOverlay);
            explore.SetPadding(Dp(18), Dp(16), Dp(16), Dp(16));
            var info = Column();
            info.AddView(Label("发现下一本想读的漫画", 15, PaperTheme.PrimaryText, true), Fill, Wrap);
            var desc = Label("进入在线书库浏览封面，收藏或读过的作品会出现在这里", 12.5f, PaperTheme.LibrarySubtext);
            desc.SetPadding(0, Dp(5), Dp(12), 0);
            info.AddView(desc, Fill, Wrap);
            explore.AddView(info, Weighted(Wrap));
            var go = PrimaryButton("去看看 →", () => ShowOnline(), size: 12.5f);
            go.SetPadding(Dp(14), 0, Dp(14), 0);
            explore.AddView(go, Wrap, Dp(38));
            explore.Click += (_, _) => ShowOnline();
            body.AddView(explore, Fill, Wrap);
            return;
        }

        var books = LibraryIndex.Filter(all.Where(b => _shelfScope == 0 || (b.Source == null) == (_shelfScope == 1)),
            _shelf.Books, _shelfQuery, _shelfSort);

        var heading = Row();
        heading.SetPadding(0, Dp(14), 0, Dp(10));
        var headingLeft = Row();
        headingLeft.AddView(Label("我的收藏", 18, PaperTheme.PrimaryText, true), Wrap, Wrap);
        var countBadge = PaperTheme.CountBadge(this, $"{books.Length} 本");
        headingLeft.AddView(countBadge, new RowParams(Wrap, Wrap) { LeftMargin = Dp(8) });
        heading.AddView(headingLeft, Weighted(Wrap));

        bool filtered = _shelfScope != 0 || _shelfQuery.Length != 0 || _shelfSort != LibrarySort.Recent;
        var filterBtn = filtered
            ? PrimaryButton("已筛选 ▾", ShelfFilter, size: 12.5f)
            : OutlinedButton("搜索与排序", ShelfFilter, size: 12.5f);
        filterBtn.SetPadding(Dp(12), 0, Dp(12), 0);
        heading.AddView(filterBtn, Wrap, Dp(36));
        body.AddView(heading, Fill, Wrap);

        body.AddView(PaperTheme.Hairline(this, PaperTheme.HairlineOverlay),
            new RowParams(Fill, Math.Max(1, Dp(1))) { BottomMargin = Dp(16) });

        if (books.Length == 0)
        {
            var emptyFilter = Column();
            emptyFilter.SetGravity(GravityFlags.CenterHorizontal);
            emptyFilter.SetPadding(Dp(16), Dp(32), Dp(16), Dp(24));
            emptyFilter.AddView(Label("没有匹配的作品", 15, PaperTheme.PrimaryText, true), Wrap, Wrap);
            var reset = OutlinedButton("清除筛选", ResetFilter, size: 13f);
            emptyFilter.AddView(reset, new RowParams(Wrap, Dp(38)) { TopMargin = Dp(12) });
            body.AddView(emptyFilter, Fill, Wrap);
            return;
        }

        var columns = Math.Clamp((width - 16) / 112, 2, 7);
        _shelfPage = Math.Min(_shelfPage, (books.Length - 1) / PageSize);
        var items = books.Skip(_shelfPage * PageSize).Take(PageSize).ToArray();
        for (var i = 0; i < items.Length; i += columns)
        {
            var row = new LinearLayout(this);
            for (int j = 0; j < columns; j++)
            {
                if (j > 0) row.AddView(new Space(this), Dp(12), 1);
                row.AddView(i + j < items.Length ? Tile(items[i + j]) : new Space(this), Weighted(Wrap));
            }
            body.AddView(row, Fill, Wrap);
        }
        if (books.Length <= PageSize) return;
        var pager = Row();
        pager.SetPadding(0, Dp(8), 0, 0);
        var prev = OutlinedButton("← 上一页", () => { _shelfPage--; ShowShelf(); }, size: 13f);
        var next = OutlinedButton("下一页 →", () => { _shelfPage++; ShowShelf(); }, size: 13f);
        if (_shelfPage == 0) prev.Visibility = ViewStates.Invisible;
        if ((_shelfPage + 1) * PageSize >= books.Length) next.Visibility = ViewStates.Invisible;
        pager.AddView(prev, Weighted(Dp(40)));
        var pageNum = Label($"  {_shelfPage + 1} / {(books.Length + PageSize - 1) / PageSize}  ", 12.5f, PaperTheme.SecondaryText, true);
        pageNum.Gravity = GravityFlags.Center;
        pager.AddView(pageNum, Wrap, Dp(40));
        pager.AddView(next, Weighted(Dp(40)));
        body.AddView(pager);
    }

    private void ResetFilter()
    {
        _shelfScope = _shelfPage = 0;
        _shelfSort = LibrarySort.Recent;
        _shelfQuery = "";
        ShowShelf();
    }

    private void ShelfFilter()
    {
        var form = Column();
        form.SetPadding(Dp(20), Dp(12), Dp(20), Dp(4));
        var input = PaperTheme.SearchInput(this, "输入书名筛选…", _shelfQuery);
        form.AddView(input, new RowParams(Fill, Dp(44)) { BottomMargin = Dp(10) });
        var scope = Picker("书目", ["所有作品", "本地漫画", "在线漫画"], _shelfScope);
        var order = Picker("排序", SortNames, (int)_shelfSort);
        var scroll = new ScrollView(this);
        scroll.AddView(form);
        new AlertDialog.Builder(this).SetTitle("搜索与排序")!.SetView(scroll)!
            .SetNegativeButton("取消", (_, _) => { })!
            .SetNeutralButton("重置", (_, _) => ResetFilter())!
            .SetPositiveButton("确定", (_, _) =>
            {
                _shelfQuery = input.Text?.Trim() ?? "";
                _shelfScope = scope.SelectedItemPosition;
                _shelfSort = (LibrarySort)order.SelectedItemPosition;
                _shelfPage = 0;
                ShowShelf();
            })!.Show();

        Spinner Picker(string title, string[] items, int selected)
        {
            var line = Row();
            line.AddView(Label(title, 13.5f, PaperTheme.SecondaryText), Dp(56), Fill);
            var options = new ArrayAdapter<string>(this, Android.Resource.Layout.SimpleSpinnerItem, items);
            options.SetDropDownViewResource(Android.Resource.Layout.SimpleSpinnerDropDownItem);
            var spinner = new Spinner(this)
            {
                Adapter = options,
                Background = PaperTheme.Shape(this, PaperTheme.AppBackground, 8f, PaperTheme.StrongBorder)
            };
            spinner.SetPadding(Dp(10), 0, Dp(10), 0);
            spinner.SetSelection(selected);
            line.AddView(spinner, Weighted(Dp(42)));
            form.AddView(line, Fill, Dp(52));
            return spinner;
        }
    }

    private View GuideCard()
    {
        var guide = _shelf.Find(BookEntry.GuideId) ?? BookEntry.Guide;
        var card = new FrameLayout(this)
        {
            Background = PaperTheme.Shape(this, PaperTheme.PanelBackground, 10f, PaperTheme.HairlineOverlay),
            ClipToOutline = true
        };
        card.AddView(new Landscape(this), Fill, Fill);
        // Subtle left-to-right paper readability wash for crisp typography over the illustration.
        var wash = new View(this)
        {
            Background = new GradientDrawable(GradientDrawable.Orientation.LeftRight,
                [Color.Argb(210, 250, 249, 246), Color.Argb(130, 250, 249, 246), Color.Transparent])
        };
        card.AddView(wash, Fill, Fill);

        var intro = Column();
        intro.SetPadding(Dp(20), Dp(18), Dp(20), Dp(18));
        var tag = Label("手势指南  ·  05 页", 11f, PaperTheme.PrimaryText, true);
        tag.Background = PaperTheme.Shape(this, Color.Argb(230, 255, 255, 255), 5f, PaperTheme.HairlineOverlay);
        tag.SetPadding(Dp(8), Dp(3), Dp(8), Dp(3));
        intro.AddView(tag, Wrap, Wrap);
        var title = Label(guide.Title, 26, PaperTheme.PrimaryText, true);
        title.SetPadding(0, Dp(10), 0, 0);
        intro.AddView(title, Wrap, Wrap);
        var action = PrimaryButton(guide.Page > 0 ? "继续试读 →" : "开始试读 →", () => OpenEntry(guide), size: 13f);
        action.SetPadding(Dp(16), 0, Dp(16), 0);
        intro.AddView(action, new RowParams(Wrap, Dp(38)) { TopMargin = Dp(14) });
        card.AddView(intro, Fill, Fill);
        // Frame hairline on top of artwork.
        card.AddView(new View(this) { Background = PaperTheme.Shape(this, Color.Transparent, 10f, PaperTheme.HairlineOverlay) }, Fill, Fill);
        card.Click += (_, _) => OpenEntry(guide);
        return card;
    }

    private sealed class Landscape(Context context) : View(context)
    {
        protected override void OnDraw(Canvas canvas)
        {
            base.OnDraw(canvas);
            canvas.Scale(Width / 1000f, Height / 500f);
            GuideBook.DrawScene(canvas, 0);
        }
    }

    private View ResumeCard(BookEntry book)
    {
        var row = Row();
        row.Background = PaperTheme.RippleSurface(this, PaperTheme.CardFrosted, 10f, PaperTheme.HairlineOverlay);
        row.SetPadding(Dp(14), Dp(12), Dp(14), Dp(12));
        row.AddView(Cover(book, feedBackdrop: true, showProgressBar: false), Dp(92), Fill);

        var text = Column();
        text.SetPadding(Dp(16), 0, 0, 0);
        text.SetGravity(GravityFlags.CenterVertical);

        var statusRow = Row();
        var dot = new View(this) { Background = PaperTheme.Shape(this, PaperTheme.Ink, 4f) };
        statusRow.AddView(dot, new RowParams(Dp(6), Dp(6)) { RightMargin = Dp(6) });
        statusRow.AddView(Label("继续阅读", 12, PaperTheme.SecondaryText, true), Wrap, Wrap);
        text.AddView(statusRow, Fill, Wrap);

        var title = Label(book.Title, 18, PaperTheme.PrimaryText, true);
        title.SetMaxLines(2);
        title.Ellipsize = TextUtils.TruncateAt.End;
        title.SetPadding(0, Dp(5), 0, 0);
        text.AddView(title, Fill, Wrap);

        var detail = Label(ProgressText(book), 12, PaperTheme.LibrarySubtext);
        detail.SetSingleLine();
        detail.Ellipsize = TextUtils.TruncateAt.Middle;
        detail.SetPadding(0, Dp(4), 0, Dp(10));
        text.AddView(detail, Fill, Wrap);

        var progress = PaperTheme.SlimProgress(this);
        progress.Max = Math.Max(1, book.Count);
        progress.Progress = Math.Min(book.Count, book.Page + 1);
        text.AddView(progress, Fill, Dp(3));

        row.AddView(text, Weighted(Fill));
        Bind(row, book);
        return row;
    }

    private View Tile(BookEntry book)
    {
        var tile = Column();
        tile.SetPadding(0, 0, 0, Dp(18));
        var badge = book.Source != null ? OnlineSourceLabel(book.Source) : null;
        tile.AddView(Cover(book, badge: badge), Fill, Wrap);
        var title = Label(book.Title, 13, PaperTheme.Ink, true);
        title.Ellipsize = TextUtils.TruncateAt.End;
        title.SetSingleLine();
        title.SetPadding(Dp(1), Dp(8), Dp(1), 0);
        tile.AddView(title, Fill, Wrap);
        var progress = Label(ProgressText(book), 11.5f, PaperTheme.LibrarySubtext);
        progress.SetSingleLine();
        progress.Ellipsize = TextUtils.TruncateAt.Middle;
        progress.SetPadding(Dp(1), Dp(2), Dp(1), 0);
        tile.AddView(progress, Fill, Wrap);
        Bind(tile, book);
        return tile;
    }

    private static string? OnlineSourceLabel(string sourceId) =>
        OnlineBook.Sources.FirstOrDefault(s => s.Id == sourceId)?.Name;

    private static string ProgressText(BookEntry book) => book.Count == 0 ? "尚未阅读" :
        (book.ChapterTitle != null ? book.ChapterTitle + " · " : "") + $"{book.Page + 1} / {book.Count} 页";

    private void Bind(View view, BookEntry book)
    {
        view.Focusable = true;
        view.Click += (_, _) => OpenEntry(book);
        view.LongClick += (_, _) =>
        {
            var actions = new List<string> { "从头阅读", "移出书架" };
            if (book.Source != null) actions.Insert(0, "查看目录");
            if (book.Location != null) actions.Insert(0, "所在目录");
            new AlertDialog.Builder(this).SetTitle(book.Title)!.SetItems(actions.ToArray(), (_, e) =>
            {
                switch (actions[e.Which])
                {
                    case "查看目录": ShowOnline(book); break;
                    case "所在目录": ShowLibraries(book.Location); break;
                    case "从头阅读":
                        _shelf.Remember(book with { Page = 0, ChapterId = null, ChapterTitle = null, Count = 0 });
                        SaveShelf();
                        OpenEntry(_shelf.Find(book.Id)!);
                        break;
                    default: ConfirmRemove(book); break;
                }
            })!.Show();
        };
    }

    private void ConfirmRemove(BookEntry book)
    {
        new AlertDialog.Builder(this).SetTitle("移出书架？")!.SetMessage("将移除阅读记录，保留原文件。")!
            .SetNegativeButton("取消", (_, _) => { })!.SetPositiveButton("移出", (_, _) =>
            {
                _shelf.Remove(book.Id);
                SaveShelf();
                if (book.Source == null)
                {
                    if (book.Location == null && !_libraries.Any(r => r.Root == book.Id)) ReleaseGrant(book.Id);
                    var path = CoverPath(book.Id);
                    _ = Task.Run(() => { try { File.Delete(path); } catch (IOException) { } });
                }
                ShowShelf();
            })!.Show();
    }

    private static readonly SemaphoreSlim ThumbnailLane = new(1, 1);

    private ImageView Cover(BookEntry entry, bool feedBackdrop = false, bool showProgressBar = true, string? badge = null)
    {
        var poster = new PosterView(this)
        {
            Background = PaperTheme.Shape(this, PaperTheme.ControlHover, 6f),
            ClipToOutline = true
        };
        var ratio = showProgressBar && entry.Count > 0 ? Math.Clamp((entry.Page + 1f) / entry.Count, 0.02f, 1f) : -1f;
        poster.BindTitle(entry.Title, ratio, badge);
        poster.SetScaleType(ImageView.ScaleType.CenterCrop);
        if (entry.Location == null) _ = LoadCoverAsync(entry, poster, _covers!.Token, feedBackdrop);
        else
        {
            CancellationTokenSource? current = null;
            poster.ViewAttachedToWindow += async (_, _) =>
            {
                using var request = current = CancellationTokenSource.CreateLinkedTokenSource(_covers!.Token);
                await LoadCoverAsync(entry, poster, request.Token, feedBackdrop);
                if (current == request) current = null;
            };
            poster.ViewDetachedFromWindow += (_, _) => current?.Cancel();
        }
        return poster;
    }

    private async Task LoadCoverAsync(BookEntry entry, ImageView view, CancellationToken token, bool feedBackdrop = false)
    {
        try
        {
            if (entry.Source != null)
            {
                if (OnlineBook.TryGetCachedCover(entry) is { } cached)
                {
                    if (!token.IsCancellationRequested)
                    {
                        view.SetImageBitmap(cached);
                        if (feedBackdrop) ShowBackdrop(entry.Id, cached);
                    }
                    return;
                }
                var onlineBitmap = await OnlineBrowser.CoverAsync(entry, token);
                if (onlineBitmap != null && !token.IsCancellationRequested)
                {
                    view.SetImageBitmap(onlineBitmap);
                    if (feedBackdrop) ShowBackdrop(entry.Id, onlineBitmap);
                    return;
                }
                if (entry.ChapterId != null && !token.IsCancellationRequested)
                {
                    await Downloads.Ready;
                    if (Downloads.Source(entry.Source) is not { } source ||
                        Downloads.Find(source, entry.ComicId!, entry.ChapterId) is not { Complete: true } saved) return;
                    using var preview = await Task.Run(async () =>
                    {
                        var data = await Downloads.Store.ReadAsync(saved.Info, 0, token).ConfigureAwait(false);
                        return LocalBook.Decode(data, 240, 340);
                    }, token);
                    if (!token.IsCancellationRequested)
                    {
                        view.SetImageBitmap(preview);
                        if (feedBackdrop) ShowBackdrop(entry.Id, preview);
                    }
                }
                return;
            }

            var path = CoverPath(entry.Id);
            var app = ApplicationContext!;
            using var bitmap = await Task.Run(async () =>
            {
                if (!File.Exists(path) && entry.Location != null)
                {
                    await ThumbnailLane.WaitAsync(token).ConfigureAwait(false);
                    try
                    {
                        if (!File.Exists(path))
                        {
                            using var uri = Uri.Parse(entry.Id)!;
                            using var book = LocalBook.Open(app, uri, token, entry.Location.ImagesOnly);
                            await SaveCoverAsync(book, path, token).ConfigureAwait(false);
                        }
                    }
                    finally { ThumbnailLane.Release(); }
                }
                return File.Exists(path) ? BitmapFactory.DecodeFile(path) : null;
            }, token);
            if (bitmap != null && !token.IsCancellationRequested)
            {
                view.SetImageBitmap(bitmap);
                if (feedBackdrop) ShowBackdrop(entry.Id, bitmap);
            }
        }
        catch (Exception) { /* The text entry still works if a thumbnail is unavailable. */ }
    }
}
