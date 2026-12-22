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
    private static readonly Color Paper = Color.ParseColor("#FFF9F7");
    private static readonly Color Ink = Color.ParseColor("#302637");
    private static readonly Color Rose = Color.ParseColor("#AD365B");
    private static readonly Color Muted = Color.ParseColor("#796D7D");
    private static readonly Color Blush = Color.ParseColor("#FFE3E9");
    private static readonly Color Mist = Color.ParseColor("#F4EBED");
    private TextView _shelfTab = null!, _webTab = null!, _libraryTab = null!, _accounts = null!;
    private LinearLayout _header = null!, _tabs = null!;
    private ImageView _logo = null!;
    private string _shelfQuery = "";
    private int _shelfScope;
    private LibrarySort _shelfSort = LibrarySort.Recent;

    private int Dp(int size) => (int)Math.Round(size * Resources!.DisplayMetrics!.Density);
    private GradientDrawable Rounded(Color color, int radius)
    {
        var shape = new GradientDrawable();
        shape.SetCornerRadius(Dp(radius));
        shape.SetColor(color);
        return shape;
    }

    private TextView Label(string text, int size, Color color, bool bold = false)
    {
        var label = new TextView(this) { Text = text, TextSize = size, Gravity = GravityFlags.CenterVertical };
        label.SetTextColor(color);
        if (bold) label.SetTypeface(Typeface.Default, TypefaceStyle.Bold);
        return label;
    }

    private TextView Button(string text, Action click, Color background, Color ink, int icon = 0)
    {
        var button = Label(text, 15, ink, true);
        button.Gravity = GravityFlags.Center;
        button.Focusable = true;
        button.Background = new RippleDrawable(ColorStateList.ValueOf(Color.Argb(32, 132, 51, 81))!,
            Rounded(background, 18), Rounded(Color.White, 18));
        if (icon != 0)
        {
            button.SetCompoundDrawablesWithIntrinsicBounds(icon, 0, 0, 0);
            button.CompoundDrawablePadding = Dp(8);
            button.CompoundDrawableTintList = ColorStateList.ValueOf(ink);
            button.LayoutChange += (_, e) =>
            {
                var width = e.Right - e.Left;
                var padding = Math.Max(0, (width - Dp(34) - (int)Math.Ceiling(button.Paint!.MeasureText(text))) / 2);
                if (button.PaddingLeft != padding) button.SetPadding(padding, 0, padding, 0);
            };
        }
        button.Click += (_, _) => click();
        return button;
    }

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
        _root.SetBackgroundColor(Paper);
        _home = Column();
        _root.AddView(_home, Fill, Fill);
        var header = _header = Row();
        header.SetPadding(Dp(20), 0, Dp(10), 0);
        var logo = _logo = new ImageView(this);
        logo.SetImageResource(Resource.Mipmap.ic_launcher);
        header.AddView(logo, Dp(33), Dp(33));
        var name = Label("PAPERLEAP", 18, Ink, true);
        name.SetMaxLines(1);
        name.SetHorizontallyScrolling(false);
        name.SetAutoSizeTextTypeUniformWithConfiguration(11, 18, 1, (int)Android.Util.ComplexUnitType.Sp);
        name.LetterSpacing = .09f;
        name.SetPadding(Dp(10), 0, 0, 0);
        header.AddView(name, Weighted(Fill));
        _updateButton = Button("新版", ShowUpdates, Blush, Rose);
        _updateButton.TextSize = 13;
        _updateButton.Visibility = ViewStates.Gone;
        header.AddView(_updateButton, Dp(52), Dp(36));
        _accounts = Button("账号与图源", () => _online?.ShowAccount(), Mist, Rose);
        _accounts.TextSize = 13;
        header.AddView(_accounts, Dp(98), Dp(38));
        var downloads = Button("离线下载", () => DownloadCenter(), Paper, Rose);
        downloads.TextSize = 13;
        header.AddView(downloads, Dp(70), Dp(44));
        _downloadButton = downloads;
        var menu = new ImageButton(this) { ContentDescription = "帮助与关于", Background = Rounded(Paper, 18) };
        menu.SetImageResource(Resource.Drawable.more);
        menu.Click += (_, _) => Help();
        header.AddView(menu, Dp(48), Dp(48));
        _home.AddView(header, Fill, Dp(62));
        _content = new FrameLayout(this);
        _home.AddView(_content, new RowParams(Fill, 0, 1));

        var tabs = _tabs = Row();
        tabs.SetPadding(Dp(6), Dp(8), Dp(6), Dp(10));
        tabs.SetBackgroundColor(Color.White);
        _shelfTab = Button("我的书架", ShowShelf, Color.Transparent, Ink, Resource.Drawable.books);
        _webTab = Button("在线书库", () => ShowOnline(), Color.Transparent, Ink, Resource.Drawable.planet);
        _libraryTab = Button("本地书库", () => ShowLibraries(), Color.Transparent, Ink, Resource.Drawable.folder);
        foreach (var tab in new[] { _shelfTab, _libraryTab, _webTab })
        {
            tab.TextSize = 14;
            tab.SetSingleLine();
            tab.SetAutoSizeTextTypeUniformWithConfiguration(10, 14, 1, (int)Android.Util.ComplexUnitType.Sp);
        }
        tabs.AddView(_shelfTab, Weighted(Dp(48)));
        tabs.AddView(_libraryTab, Weighted(Dp(48)));
        tabs.AddView(_webTab, Weighted(Dp(48)));
        _home.AddView(tabs, Fill, Wrap);
    }

    private TextView _downloadButton = null!;

    internal void AdjustNavigation()
    {
        var config = Resources!.Configuration!;
        bool compact = config.ScreenHeightDp < 430;
        bool chapter = compact && _online?.HasDetail == true;
        _header.Visibility = chapter ? ViewStates.Gone : ViewStates.Visible;
        _logo.Visibility = config.ScreenWidthDp < 352 && _online != null ? ViewStates.Gone : ViewStates.Visible;
        _header.LayoutParameters = new RowParams(Fill, Dp(compact ? 48 : 62));
        _tabs.Visibility = chapter ? ViewStates.Gone : ViewStates.Visible;
        _tabs.SetPadding(Dp(6), Dp(compact ? 0 : 8), Dp(6), Dp(compact ? 0 : 10));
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
            tab.SetTextColor(active ? Rose : Muted);
            tab.CompoundDrawableTintList = ColorStateList.ValueOf(active ? Rose : Muted);
            tab.Background = Rounded(active ? Blush : Color.Transparent, 18);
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
        var edge = Dp(Math.Max(18, (width - 840) / 2));
        body.SetPadding(edge, Dp(6), edge, Dp(24));
        scroll.AddView(body, Fill, Wrap);
        var latest = _shelf.Books.FirstOrDefault(b => b.Count > 0 && b.Id != BookEntry.GuideId);
        if (latest == null)
            body.AddView(GuideCard(), Fill, Dp(190));
        else
            body.AddView(ResumeCard(latest), Fill, Dp(156));

        var imports = Row();
        imports.SetPadding(0, Dp(16), 0, Dp(8));
        imports.AddView(Button("打开文件", () => Pick(PickFile), Rose, Color.White, Resource.Drawable.file), Weighted(Dp(54)));
        imports.AddView(new Space(this), Dp(12), 1);
        imports.AddView(Button("图片文件夹", () => Pick(PickFolder), Blush, Rose, Resource.Drawable.folder), Weighted(Dp(54)));
        body.AddView(imports, Fill, Wrap);

        var all = _shelf.Books.Where(b => b.Id != BookEntry.GuideId).ToArray();
        if (all.Length == 0)
        {
            var formats = Label("支持 PDF、CBZ、ZIP、7Z 和常用图片格式", 13, Muted);
            formats.Gravity = GravityFlags.Center;
            body.AddView(formats, Fill, Dp(32));
            body.AddView(Label("开始收藏", 21, Ink, true), Fill, Dp(66));
            var explore = Row();
            explore.Background = Rounded(Mist, 20);
            explore.SetPadding(Dp(18), Dp(12), Dp(14), Dp(12));
            var info = Column();
            info.AddView(Label("在线找漫画", 16, Ink, true), Fill, Dp(30));
            info.AddView(Label("收藏或读过的作品会出现在这里", 13, Muted));
            explore.AddView(info, Weighted(Wrap));
            explore.AddView(Button("去看看  ›", () => ShowOnline(), Color.White, Rose), Dp(88), Dp(44));
            explore.Click += (_, _) => ShowOnline();
            body.AddView(explore, Fill, Wrap);
            return;
        }

        var books = LibraryIndex.Filter(all.Where(b => _shelfScope == 0 || (b.Source == null) == (_shelfScope == 1)),
            _shelf.Books, _shelfQuery, _shelfSort);
        var heading = Row();
        heading.AddView(Label($"我的收藏  {books.Length}", 18, Ink, true), Weighted(Fill));
        bool filtered = _shelfScope != 0 || _shelfQuery.Length != 0 || _shelfSort != LibrarySort.Recent;
        heading.AddView(Button(filtered ? "已筛选 ▾" : "搜索与排序", ShelfFilter, filtered ? Blush : Mist, Rose), Dp(108), Dp(42));
        body.AddView(heading, Fill, Dp(58));
        if (books.Length == 0)
        {
            body.AddView(Button("没有匹配的作品，点此清除筛选", ResetFilter, Mist, Rose), Fill, Dp(56));
            return;
        }
        var columns = Math.Clamp((width - 18) / 110, 2, 7);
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
        var prev = Button("上一页", () => { _shelfPage--; ShowShelf(); }, Mist, Ink);
        var next = Button("下一页", () => { _shelfPage++; ShowShelf(); }, Mist, Ink);
        if (_shelfPage == 0) prev.Visibility = ViewStates.Invisible;
        if ((_shelfPage + 1) * PageSize >= books.Length) next.Visibility = ViewStates.Invisible;
        pager.AddView(prev, Weighted(Dp(48)));
        pager.AddView(Label($"   {_shelfPage + 1} / {(books.Length + PageSize - 1) / PageSize}   ", 14, Ink));
        pager.AddView(next, Weighted(Dp(48)));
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
        form.SetPadding(Dp(20), Dp(10), Dp(20), 0);
        var input = new EditText(this) { Text = _shelfQuery, Hint = "输入书名", TextSize = 16 };
        input.SetSingleLine();
        input.SetTextColor(Ink);
        form.AddView(input, Fill, Dp(56));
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
            line.AddView(Label(title, 14, Muted), Dp(70), Fill);
            var options = new ArrayAdapter<string>(this, Android.Resource.Layout.SimpleSpinnerItem, items);
            options.SetDropDownViewResource(Android.Resource.Layout.SimpleSpinnerDropDownItem);
            var spinner = new Spinner(this) { Adapter = options };
            spinner.SetSelection(selected);
            line.AddView(spinner, Weighted(Fill));
            form.AddView(line, Fill, Dp(58));
            return spinner;
        }
    }

    private View GuideCard()
    {
        var guide = _shelf.Find(BookEntry.GuideId) ?? BookEntry.Guide;
        var card = new FrameLayout(this) { Background = Rounded(Blush, 24), ClipToOutline = true };
        card.AddView(new Landscape(this), Fill, Fill);
        var intro = Column();
        intro.SetPadding(Dp(20), Dp(23), 0, 0);
        intro.AddView(Label("手势指南   /   05 页", 13, Ink, true), Wrap, Dp(26));
        intro.AddView(Label(guide.Title, 30, Ink, true), Wrap, Dp(54));
        var action = Button(guide.Page > 0 ? "继续试读" : "开始试读", () => OpenEntry(guide), Ink, Color.White);
        intro.AddView(action, new RowParams(Dp(104), Dp(42)) { TopMargin = Dp(12) });
        card.AddView(intro, Fill, Fill);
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
        row.Background = Rounded(Blush, 20);
        row.SetPadding(Dp(14), Dp(12), Dp(14), Dp(12));
        row.AddView(Cover(book), Dp(94), Fill);
        var text = Column();
        text.SetPadding(Dp(16), 0, 0, 0);
        text.SetGravity(GravityFlags.CenterVertical);
        text.AddView(Label("继续阅读   ›", 14, Rose, true), Fill, Dp(30));
        var title = Label(book.Title, 21, Ink, true);
        title.SetMaxLines(2);
        title.Ellipsize = TextUtils.TruncateAt.End;
        text.AddView(title);
        var detail = Label(ProgressText(book), 13, Muted);
        detail.SetSingleLine();
        detail.Ellipsize = TextUtils.TruncateAt.Middle;
        text.AddView(detail, Fill, Dp(32));
        var progress = new ProgressBar(this, null, Android.Resource.Attribute.ProgressBarStyleHorizontal)
        {
            Max = book.Count, Progress = book.Page + 1
        };
        text.AddView(progress, Fill, Dp(10));
        row.AddView(text, Weighted(Fill));
        Bind(row, book);
        return row;
    }

    private View Tile(BookEntry book)
    {
        var tile = Column();
        tile.SetPadding(0, 0, 0, Dp(16));
        tile.AddView(Cover(book), Fill, Wrap);
        var title = Label(book.Title, 14, Ink, true);
        title.Ellipsize = TextUtils.TruncateAt.End;
        title.SetSingleLine();
        title.SetPadding(0, Dp(6), 0, 0);
        tile.AddView(title, Fill, Wrap);
        var progress = Label(ProgressText(book), 12, Muted);
        progress.SetSingleLine();
        progress.Ellipsize = TextUtils.TruncateAt.Middle;
        tile.AddView(progress);
        Bind(tile, book);
        return tile;
    }

    private static string ProgressText(BookEntry book) => book.Count == 0 ? "尚未阅读" :
        (book.ChapterTitle != null ? book.ChapterTitle + "  ·  " : "") + $"{book.Page + 1} / {book.Count} 页";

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

    private ImageView Cover(BookEntry entry)
    {
        var poster = new PosterView(this) { Background = Rounded(Mist, 12), ClipToOutline = true };
        poster.BindTitle(entry.Title);
        poster.SetScaleType(ImageView.ScaleType.CenterCrop);
        if (entry.Location == null) _ = LoadCoverAsync(entry, poster, _covers!.Token);
        else
        {
            CancellationTokenSource? current = null;
            poster.ViewAttachedToWindow += async (_, _) =>
            {
                using var request = current = CancellationTokenSource.CreateLinkedTokenSource(_covers!.Token);
                await LoadCoverAsync(entry, poster, request.Token);
                if (current == request) current = null;
            };
            poster.ViewDetachedFromWindow += (_, _) => current?.Cancel();
        }
        return poster;
    }

    private async Task LoadCoverAsync(BookEntry entry, ImageView view, CancellationToken token)
    {
        try
        {
            if (entry.Source != null)
            {
                if (OnlineBook.TryGetCachedCover(entry) is { } cached)
                {
                    if (!token.IsCancellationRequested) view.SetImageBitmap(cached);
                    return;
                }
                var onlineBitmap = await OnlineBrowser.CoverAsync(entry, token);
                if (onlineBitmap != null && !token.IsCancellationRequested)
                {
                    view.SetImageBitmap(onlineBitmap);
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
                    if (!token.IsCancellationRequested) view.SetImageBitmap(preview);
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
            if (bitmap != null && !token.IsCancellationRequested) view.SetImageBitmap(bitmap);
        }
        catch (Exception) { /* The text entry still works if a thumbnail is unavailable. */ }
    }
}
